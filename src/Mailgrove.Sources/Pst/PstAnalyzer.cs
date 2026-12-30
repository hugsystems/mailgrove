using System.Diagnostics;
using Mailgrove.Contracts;

namespace Mailgrove.Sources.Pst;

/// <summary>
/// Looks at a PST before it is imported: number of mails (the ones an import would take), file size, folders with mails, and the speed of
/// a quick sample read (the first <c>sampleSize</c> mails are rebuilt as .eml and thrown away). Read-only; the file is never changed and
/// Outlook is not involved. The import itself may run through Outlook, which is slower: <see cref="ImportEstimate"/> allows for that.
/// </summary>
public static class PstAnalyzer
{
    public const int DefaultSampleSize = 30;

    public static Task<PstAnalysis> AnalyzeAsync(string pstPath, int sampleSize, CancellationToken ct) =>
        Task.Run(() => Analyze(pstPath, sampleSize, ct), ct);

    private static PstAnalysis Analyze(string pstPath, int sampleSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(pstPath)) throw new FileNotFoundException("PST file not found.", pstPath);
        var bytes = new FileInfo(pstPath).Length;

        using var handle = new XstFileHandle(pstPath);
        long mails = 0;
        var folders = 0;
        var sampled = 0;
        var sampleTime = TimeSpan.Zero;
        // U6: which addresses do the mails point to? Headers only, a few hundred items of each kind are enough.
        var sentSenders = new Dictionary<string, int>(StringComparer.Ordinal);
        var receivedTo = new Dictionary<string, int>(StringComparer.Ordinal);
        int sentLooked = 0, receivedLooked = 0;

        foreach (var (folder, path) in PstFileSource.WalkFolders(handle.File.RootFolder, ""))
        {
            ct.ThrowIfCancellationRequested();
            if (PstFolderFilter.IsDeletedItems(path)) continue;   // an import skips them too
            long inFolder = 0;
            var sentFolder = PstFolderFilter.IsSentItems(path);
            foreach (var message in folder.Messages)
            {
                ct.ThrowIfCancellationRequested();
                if (!PstMessageInfo.IsMailLike(message)) continue;
                inFolder++;
                if (sentFolder && sentLooked < EvidenceSampleSize) { sentLooked++; Count(sentSenders, PstMessageInfo.SenderAddress(message)); }
                else if (!sentFolder && receivedLooked < EvidenceSampleSize)
                {
                    receivedLooked++;
                    foreach (var a in PstMessageInfo.RecipientAddresses(message).Distinct(StringComparer.Ordinal)) Count(receivedTo, a);
                }
                if (sampled >= sampleSize) continue;
                var sw = Stopwatch.StartNew();
                using (PstEmlBuilder.Export(message, "analysis")) { }
                sw.Stop();
                sampleTime += sw.Elapsed;
                sampled++;
            }
            if (inFolder > 0) { folders++; mails += inFolder; }
        }
        return new PstAnalysis(mails, bytes, folders, sampled, sampleTime)
        {
            Evidence = new AddressEvidence(sentSenders, sentLooked, receivedTo, receivedLooked),
        };
    }

    private const int EvidenceSampleSize = 500;

    private static void Count(Dictionary<string, int> counts, string? address)
    {
        if (AddressDetection.Clean(address) is { } a) counts[a] = counts.GetValueOrDefault(a) + 1;
    }
}
