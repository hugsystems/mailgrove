using System.Runtime.CompilerServices;
using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>A mail source with invented mail only: <see cref="Count"/> messages in two folders, byte-stable, with a Message-ID.</summary>
internal sealed class SyntheticSource(string account) : IMailSource
{
    public const int Count = 12;

    public SourceKind Kind => SourceKind.Imap;
    public SourceCursor CurrentCursor => new(account, "0");

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        for (var i = 0; i < Count; i++)
        {
            var date = new DateTimeOffset(2024, 3, 1 + i, 9, 0, 0, TimeSpan.Zero);
            var subject = $"Rechnung Nummer {i}";
            var envelope = new MessageEnvelope
            {
                AccountId = account, FolderPath = i % 2 == 0 ? "Inbox" : "Projekte", Source = SourceKind.Imap, SourceItemId = i.ToString(), Format = MessageFormat.Eml,
                Date = date, Subject = subject, From = "anna@example.test", To = ["me@example.test"], MessageIdHeader = $"<restore-{i}@example.test>",
            };
            var bytes = Encoding.UTF8.GetBytes($"Message-ID: <restore-{i}@example.test>\r\nDate: {date:R}\r\nSubject: {subject}\r\nFrom: Anna <anna@example.test>\r\nTo: me@example.test\r\n\r\nBetreff {i}: bitte um Zahlung.\r\n");
            yield return new SourceMessage(envelope, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));
        }
    }
}

internal static class SyntheticArchive
{
    /// <summary>
    /// Archives <see cref="SyntheticSource"/> for every IMAP account of <paramref name="settings"/> the way a real run does (real store, SQLite index and
    /// parser), so that the archive holds packs, the index and the configuration backup. Returns the number of archived messages.
    /// </summary>
    public static async Task<long> ArchiveAsync(AppSettings settings, ICredentialStore credentials)
    {
        Directory.CreateDirectory(settings.LocalDataDir);
        await using var store = RealBackend.CreateStore(settings, credentials);
        using var index = RealBackend.CreateIndex(settings);
        var runner = new ArchiveRunner(store, index, RealBackend.CreateParser(), new DelegateMailSourceFactory(a => new SyntheticSource(a.Id)),
            settings.LocalDataDir, null, TimeProvider.System);
        var report = await runner.RunAsync(settings.Accounts.Where(a => a.Kind == SourceKind.Imap).ToList());
        Assert.Empty(report.Summary.Errors);
        return report.Summary.Added;
    }
}
