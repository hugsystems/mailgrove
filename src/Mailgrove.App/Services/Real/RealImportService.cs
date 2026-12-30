using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Pst;

namespace Mailgrove.App.Services.Real;

/// <summary>
/// Import dialog and queue view backend (U6). The analysis reads the PST in the app (read only, no Outlook). The imports themselves run in
/// the queue worker, <c>Mailgrove.Agent.exe import worker</c> (only the agent writes the archive), which the app starts in the background and
/// which goes on when the app is closed. The queue is the file <c>import-queue.json</c>; app, agent and command line all work on it.
/// </summary>
public sealed class RealImportService(ISettingsService settings) : IImportService
{
    private string Dir => settings.Current.LocalDataDir;
    /// <summary>Called on the UI thread: a locked file must not freeze the window for long.</summary>
    private ImportQueueStore Store => new(Dir, readWait: TimeSpan.FromMilliseconds(100), editWait: TimeSpan.FromSeconds(3));

    public Task<PstAnalysis> AnalyzeAsync(string pstPath, CancellationToken ct) =>
        PstAnalyzer.AnalyzeAsync(pstPath, PstAnalyzer.DefaultSampleSize, ct);

    public ImportQueueSnapshot ReadQueue() => Store.Read();

    public Task<ImportEnqueueResult> EnqueueAsync(ImportEntry entry, PstAnalysis? analysis, DateOnly? rangeFrom, DateOnly? rangeTo)
    {
        var addresses = AddressGroups.JoinList(entry.AllAddresses);
        var result = Store.Enqueue(entry.Id, entry.PstFilePath, entry.DisplayName, addresses.Length == 0 ? null : addresses,
            analysis?.MailCount ?? 0, analysis?.TotalBytes ?? 0, rangeFrom, rangeTo);
        EnsureWorker();
        return Task.FromResult(result);
    }

    public void Pause(string importId) => Store.Pause(importId);

    public void Resume(string importId)
    {
        if (Store.Resume(importId)) EnsureWorker();
    }

    public void Cancel(string importId) => Store.Remove(importId);

    public void EnsureWorker() => ImportWorkerLauncher.EnsureRunning(Dir);
}
