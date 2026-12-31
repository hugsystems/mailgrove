using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.E2E.Tests;

/// <summary>
/// Package S2, end to end with the real agent exe (no Docker needed): an archive on two targets, a third one is added,
/// "sync --dry-run" shows what is missing, a sync is cancelled in the middle, the next sync copies only the rest, "verify --deep" is ok per target.
/// Targets: a local folder and folders on the loopback admin share (\\localhost\C$\...) as far as that works.
/// </summary>
[Collection("agent-e2e")]
public sealed class StorageSyncEndToEndTests(ITestOutputHelper output)
{
    private void Step(string text) => output.WriteLine(text);

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static int PackCount(string share) =>
        Directory.Exists(Path.Combine(share, "packs")) ? Directory.GetFiles(Path.Combine(share, "packs"), "*.zip", SearchOption.AllDirectories).Length : 0;

    [Fact]
    public async Task ThirdTarget_DryRun_CancelInTheMiddle_ResumeCopiesOnlyTheRest_VerifyIsOkPerTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "mg-s2-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var (shareBase, smb, note) = ShareChooser.Choose(root);
        var shareB = shareBase + "-s2-zweit";
        var shareC = shareBase + "-s2-drittes";
        var archiveA = Path.Combine(root, "archiv-lokal");
        Step($"Speicherorte: lokal {archiveA}; zweit {shareB}; drittes {shareC} ({note})");
        try
        {
            // ---- 1. archive on two targets
            Directory.CreateDirectory(archiveA);
            Directory.CreateDirectory(shareB);
            const int mails = 48;
            await using (var store = new ReplicatedArchiveStore(
                [new StoreTarget("lokal", "lokal", archiveA, true), new StoreTarget("zweit", "zweit", shareB, true)], dataDir, 40_000, "E2E"))
            {
                for (var i = 1; i <= mails; i++)
                {
                    var head = Encoding.ASCII.GetBytes($"Message-ID: <{i}@e2e>\r\nSubject: S2 {i}\r\n\r\n");
                    var body = new byte[20_000];
                    new Random(i).NextBytes(body);
                    using var ms = new MemoryStream(head.Concat(Encoding.ASCII.GetBytes(Convert.ToBase64String(body))).ToArray());
                    await store.PutAsync(new MessageEnvelope
                    {
                        AccountId = "e2e", FolderPath = "INBOX", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                        Subject = $"S2 {i}", From = "a@example.org", To = ["b@example.org"], Date = DateTimeOffset.UtcNow,
                    }, ms, default);
                }
                await store.FlushAsync(default);
            }
            var total = PackCount(archiveA);
            Step($"1. Archive with 2 targets: {mails} emails in {total} archive files per target");
            Assert.True(total >= 8);
            Assert.Equal(total, PackCount(shareB));

            // ---- 2. a third target is added (settings.json, like the app saves it)
            var settings = new AppSettings
            {
                LocalDataDir = dataDir,
                Storages =
                [
                    new StorageTarget { Id = "lokal", DisplayName = "lokal", Kind = StorageKind.LocalFolder, Path = archiveA },
                    new StorageTarget { Id = "zweit", DisplayName = "zweit", Kind = smb ? StorageKind.SmbShare : StorageKind.LocalFolder, Path = shareB },
                    new StorageTarget { Id = "drittes", DisplayName = "drittes", Kind = smb ? StorageKind.SmbShare : StorageKind.LocalFolder, Path = shareC },
                ],
            };
            Directory.CreateDirectory(shareC);
            new SettingsService(Path.Combine(dataDir, "settings.json")).Save(settings);

            var status0 = await AgentCli.RunAsync(dataDir, "status");
            Step("   status vorher: " + status0.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith("Storage locations:"))?.Trim());
            Assert.Contains("drittes: 0 of", status0.Stdout);

            // ---- 3. dry run
            var dry = await AgentCli.RunAsync(dataDir, "sync", "--storage", "drittes", "--dry-run");
            Step($"3. sync --dry-run: exit {dry.ExitCode}: {dry.Stdout.Split('\n').Skip(1).FirstOrDefault()?.Trim()}");
            Assert.True(dry.ExitCode == 0, dry.All);
            Assert.Equal(total, (int)dry.Number(@"(\d+) archive files missing"));
            Assert.Equal(0, PackCount(shareC));
            Assert.False(File.Exists(Path.Combine(shareC, "format.json")));

            // ---- 4. sync, cancelled in the middle
            var psi = AgentCli.StartInfo(dataDir, "sync", "--storage", "drittes");
            psi.Environment["MAILGROVE_SYNC_PACK_DELAY_MS"] = "700";       // makes the cancel reproducible
            using (var p = AgentCli.Start(psi))
            {
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                var deadline = DateTime.UtcNow.AddMinutes(2);
                while (PackCount(shareC) < 3 && !p.HasExited && DateTime.UtcNow < deadline) await Task.Delay(100);
                CancelRequest.Request(dataDir);                            // the existing cancel mechanism of the app
                Assert.True(p.WaitForExit(60_000), "Agent did not react to the cancellation.");
                var o = await stdout;
                var e = await stderr;
                Step($"4. sync cancelled: exit {p.ExitCode}, {PackCount(shareC)} of {total} archive files on the target");
                Assert.True(p.ExitCode == 130, o + e);
                Assert.Contains("resume", e);
            }
            var copiedFirst = PackCount(shareC);
            Assert.InRange(copiedFirst, 3, total - 1);
            Assert.Empty(Directory.GetFiles(shareC, "*.tmp", SearchOption.AllDirectories));
            var status = new RunStatusStore(dataDir).Read()!;
            Assert.Equal(RunState.Cancelled, status.State);
            var history = new RunHistory(dataDir).ReadLast(5);
            Assert.Equal("sync", history[^1].Kind);
            Assert.Equal(RunState.Cancelled, history[^1].State);

            // ---- 5. sync again: only the rest
            var again = await AgentCli.RunAsync(dataDir, "sync", "--storage", "drittes");
            Assert.True(again.ExitCode == 0, $"exit {again.ExitCode}\n{again.All}");   // before anything is looked for in the output: an agent that was ended has none
            var rest = (int)again.Number(@"(\d+) of \d+ archive files copied");
            Step($"5. sync again: exit {again.ExitCode}, copied {rest} archive files (expected {total - copiedFirst})");
            Assert.True(again.ExitCode == 0, again.All);
            Assert.Equal(total - copiedFirst, rest);
            Assert.Equal(total, PackCount(shareC));

            var third = await AgentCli.RunAsync(dataDir, "sync", "--storage", "drittes");
            Assert.Contains("complete, nothing to copy", third.Stdout);

            // ---- 6. verify per target
            var verify = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step("6. verify --deep: exit " + verify.ExitCode + ": " + verify.Stdout.Split('\n')[0].Trim());
            Assert.True(verify.ExitCode == 0, verify.All);
            Assert.Contains($"lokal: {total} archive files, {mails} emails, ok", verify.Stdout);
            Assert.Contains($"zweit: {total} archive files, {mails} emails, ok", verify.Stdout);
            Assert.Contains($"drittes: {total} archive files, {mails} emails, ok", verify.Stdout);
            Assert.Contains($"distinct: {mails} emails", verify.Stdout);
            Assert.Contains("Problems: 0", verify.Stdout);

            var statusEnd = await AgentCli.RunAsync(dataDir, "status");
            Step("   status nachher: " + statusEnd.Stdout.Split('\n').FirstOrDefault(l => l.StartsWith("Storage locations:"))?.Trim());
            Assert.DoesNotContain("missing", statusEnd.Stdout.Split('\n').First(l => l.StartsWith("Storage locations:")));
        }
        finally
        {
            foreach (var d in new[] { root, shareB, shareC, shareBase })
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
