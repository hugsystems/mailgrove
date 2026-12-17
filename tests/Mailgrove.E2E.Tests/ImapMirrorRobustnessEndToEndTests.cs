using System.Security.Cryptography;
using System.Text;
using Mailgrove.Store;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.E2E.Tests;

/// <summary>
/// RV2-D B-08: the IMAP mirror fails in the middle of a delivery. What was delivered stays confirmed, what failed stays unconfirmed (so
/// nothing that depends on it is deleted), and a later pass completes the rest without duplicates. Own GreenMail container, own port.
/// </summary>
[Collection("agent-e2e")]
public sealed class ImapMirrorRobustnessEndToEndTests(ITestOutputHelper output)
{
    private static byte[] Mail(int i) => Encoding.ASCII.GetBytes(
        $"Message-ID: <p1-{i}@example.test>\r\nDate: Mon, 0{i} Jan 2024 10:00:00 +0000\r\nFrom: a@example.test\r\nTo: b@example.test\r\nSubject: P1 test {i}\r\n\r\nBody {i}\r\n");

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static ImapDelivery Delivery(byte[] bytes, int i) =>
        new(Sha(bytes), "acc", "INBOX", new DateTimeOffset(2024, 1, i, 10, 0, 0, TimeSpan.Zero), bytes.Length, false, $"P1 test {i}");

    private static ImapMirror NewMirror(GreenMail gm, string localDir)
    {
        var options = new ImapStoreOptions("127.0.0.1", gm.ImapPort, false, GreenMail.UserB, "Mailgrove",
            () => (GreenMail.UserB, gm.PasswordB)) { AcceptAnyCertificate = true };
        return new ImapMirror(new StoreTarget("nas", "NAS", "imap://nas", false, options), localDir, null, readOnly: false);
    }

    [DockerFact]
    public async Task ItemFailsMidDelivery_OthersAreDelivered_FailedOneStaysUnconfirmed_RetryCompletesWithoutDuplicates()
    {
        var local = Path.Combine(Path.GetTempPath(), "mg-p1-mirror-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(local);
        GreenMail? gm = null;
        try
        {
            gm = await GreenMail.StartAsync();
            var mails = Enumerable.Range(1, 3).Select(Mail).ToArray();
            var all = mails.Select((m, i) => Delivery(m, i + 1)).ToList();
            var bytesBySha = mails.ToDictionary(Sha);
            var broken = all[1].Sha256;
            var mirror = NewMirror(gm, local);

            // the second message cannot be read from the archive (damaged pack): the item fails, the delivery goes on
            var first = await mirror.DeliverAsync(all, (d, _) => d.Sha256 == broken
                    ? throw new InvalidDataException("pack damaged")
                    : Task.FromResult(bytesBySha[d.Sha256]),
                retryDelays: [], report: null, TimeSpan.Zero, CancellationToken.None);
            output.WriteLine($"first pass: delivered {first.Delivered}, failed {first.Failed.Count}, error {first.Error}");

            Assert.Equal(2, first.Delivered);
            Assert.Single(first.Failed);
            Assert.Null(first.Error);
            Assert.False(first.Cancelled);
            Assert.True(mirror.IsDelivered(all[0].Sha256));
            Assert.False(mirror.IsDelivered(broken));                          // unconfirmed: a delete that needs this copy must wait
            Assert.True(mirror.IsDelivered(all[2].Sha256));
            Assert.Single(mirror.MissingOf(all));

            // cut off after the first mail of the next pass (cancel), then resume
            using var cts = new CancellationTokenSource();
            var second = await mirror.DeliverAsync(mirror.MissingOf(all), (d, _) => Task.FromResult(bytesBySha[d.Sha256]),
                [], report: null, TimeSpan.Zero, cts.Token);
            Assert.Equal(1, second.Delivered);
            Assert.Empty(second.Failed);
            Assert.Empty(mirror.MissingOf(all));

            // a further pass has nothing to do and writes nothing new
            var third = await mirror.DeliverAsync(all, (d, _) => Task.FromResult(bytesBySha[d.Sha256]), [], null, TimeSpan.Zero, CancellationToken.None);
            Assert.Equal(0, third.Delivered);
            Assert.Equal(0, third.Bytes);

            // the server really holds exactly the three messages (checked on the server, not in the local map)
            var onServer = await mirror.ConfirmOnServerAsync(all.Select(d => d.Sha256).ToList(), CancellationToken.None);
            Assert.Equal(3, onServer.Count);
            Assert.Equal(3, mirror.Map.Count);
        }
        finally
        {
            gm?.Dispose();
            try { Directory.Delete(local, true); } catch (IOException) { }
        }
    }

    [DockerFact]
    public async Task CancelAfterTheFirstMail_ReportsCancelled_AndTheResumeDeliversTheRest()
    {
        var local = Path.Combine(Path.GetTempPath(), "mg-p1-mirror-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(local);
        GreenMail? gm = null;
        try
        {
            gm = await GreenMail.StartAsync();
            var mails = Enumerable.Range(1, 3).Select(Mail).ToArray();
            var all = mails.Select((m, i) => Delivery(m, i + 1)).ToList();
            var bytesBySha = mails.ToDictionary(Sha);
            var mirror = NewMirror(gm, local);

            using var cts = new CancellationTokenSource();
            var cut = await mirror.DeliverAsync(all, (d, _) => Task.FromResult(bytesBySha[d.Sha256]), [],
                report: (_, delivered, _) => { if (delivered == 1) cts.Cancel(); }, TimeSpan.Zero, cts.Token);

            Assert.True(cut.Cancelled);
            Assert.Equal(1, cut.Delivered);
            Assert.Equal(2, mirror.MissingOf(all).Count);

            var resumed = await mirror.DeliverAsync(mirror.MissingOf(all), (d, _) => Task.FromResult(bytesBySha[d.Sha256]), [], null, TimeSpan.Zero, CancellationToken.None);

            Assert.Equal(2, resumed.Delivered);
            Assert.Empty(mirror.MissingOf(all));
            Assert.Equal(3, (await mirror.ConfirmOnServerAsync(all.Select(d => d.Sha256).ToList(), CancellationToken.None)).Count);
        }
        finally
        {
            gm?.Dispose();
            try { Directory.Delete(local, true); } catch (IOException) { }
        }
    }
}
