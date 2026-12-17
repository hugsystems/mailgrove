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

        foreach (var (folder, path) in PstFileSource.WalkFolders(handle.File.RootFolder, ""))
        {
            ct.ThrowIfCancellationRequested();
            if (PstFolderFilter.IsDeletedItems(path)) continue;   // an import skips them too
            long inFolder = 0;
            foreach (var message in folder.Messages)
            {
                ct.ThrowIfCancellationRequested();
                if (!PstMessageInfo.IsMailLike(message)) continue;
                inFolder++;
                if (sampled >= sampleSize) continue;
                var sw = Stopwatch.StartNew();
                using (PstEmlBuilder.Export(message, "analysis")) { }
                sw.Stop();
                sampleTime += sw.Elapsed;
                sampled++;
            }
            if (inFolder > 0) { folders++; mails += inFolder; }
        }
        return new PstAnalysis(mails, bytes, folders, sampled, sampleTime);
    }
}
