using Mailgrove.App.Helpers;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;
using Mailgrove.Sources.Pst;

namespace Mailgrove.App.Services.Real;

/// <summary>
/// Import dialog backend. The analysis reads the PST in the app (read only, no Outlook). The import itself runs as
/// <c>Mailgrove.Agent.exe import-pst &lt;file&gt; --address &lt;a&gt;</c> (only the agent writes the archive) and is followed through status.json.
/// Stopping uses the same cancel.request as an archive run; the agent keeps its own cursor for the file, so the same file continues.
/// </summary>
public sealed class RealImportService(ISettingsService settings) : IImportService
{
    private string Dir => settings.Current.LocalDataDir;

    public Task<PstAnalysis> AnalyzeAsync(string pstPath, CancellationToken ct) =>
        PstAnalyzer.AnalyzeAsync(pstPath, PstAnalyzer.DefaultSampleSize, ct);

    public async Task<ImportRunOutcome> RunAsync(string pstPath, string? address, IProgress<RunProgress> progress, CancellationToken ct)
    {
        var agent = AgentProcess.Locate() ?? throw new FileNotFoundException(L10n.Get("Real.AgentMissing"));
        var args = new List<string> { "import-pst", pstPath };
        if (!string.IsNullOrWhiteSpace(address)) { args.Add("--address"); args.Add(address); }
        var started = DateTimeOffset.UtcNow;

        using var poll = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            var store = new RunStatusStore(Dir);
            while (!poll.IsCancellationRequested)
            {
                try
                {
                    if (store.Read() is { State: RunState.Running } s)
                        progress.Report(new RunProgress(s.CurrentAccountId ?? "", s.Phase ?? "", s.Processed, s.Total, s.CurrentItem));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                try { await Task.Delay(500, poll.Token); } catch (OperationCanceledException) { }
            }
        });

        int code;
        string output;
        try { (code, output) = await AgentProcess.RunAsync(agent, args, Dir, null, ct); }
        finally { poll.Cancel(); await watcher; }

        var entry = new RunHistory(Dir).ReadLast(8).LastOrDefault(e => e.Kind == "import-pst" && e.Started >= started.AddSeconds(-2));
        var skipped = (entry?.Errors ?? []).Select(ImportSkippedParser.Parse).ToList();
        var result = new ImportResult(entry?.Added ?? 0, entry?.Duplicates ?? 0, skipped);
        return code switch
        {
            0 => new ImportRunOutcome(false, false, result, null),
            130 => new ImportRunOutcome(true, false, result, null),
            3 when entry is not null => new ImportRunOutcome(false, false, result, null),   // some mails skipped: the result lists them
            3 => new ImportRunOutcome(false, true, result, Loc.Get("Run.AlreadyRunningAny")),
            _ => new ImportRunOutcome(false, true, result, LastLines(output)),
        };
    }

    public void Cancel()
    {
        try { CancelRequest.Request(Dir); } catch (IOException) { }
    }

    private static string? LastLines(string output) =>
        string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(2)) is { Length: > 0 } t ? t : null;
}
