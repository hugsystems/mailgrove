using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class RunsListCommand : CliCommand
{
    public override string Path => "runs list";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("limit", "n")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        if (!int.TryParse(ctx.Opt("limit") ?? "20", out var limit) || limit is < 1 or > 1000) return ctx.Usage(Loc.Format("Cli.LimitRange", 1000));
        var runs = (await new RunHistory(ctx.Settings.LocalDataDir).ReadLastAsync(limit, ctx.Ct)).Reverse().ToList();   // newest first
        return ctx.Emit(new { runs = runs.Select(RunView).ToList() }, o =>
        {
            if (runs.Count == 0) { o.WriteLine(Loc.Get("Cli.NoRun")); return; }
            for (var i = 0; i < runs.Count; i++) o.WriteLine($"{i + 1,3}  {RunLine(runs[i])}");
        });
    }

    internal static object RunView(RunHistoryEntry h) => new
    {
        kind = h.Kind, state = h.State.ToString().ToLowerInvariant(), startedAt = h.Started, finishedAt = h.Finished, scheduled = h.Scheduled, added = h.Added,
        duplicates = h.Duplicates, deleted = h.Deleted, wouldDelete = h.WouldDelete, packs = h.Packs, bytes = h.Bytes, target = h.Target, errors = h.Errors,
    };

    internal static string RunLine(RunHistoryEntry h) => $"{h.Started.ToLocalTime():yyyy-MM-dd HH:mm}  {h.State}  {RunText(h)}";

    /// <summary>What a run did, in the words for its kind (the same as in the window).</summary>
    internal static string RunText(RunHistoryEntry h)
    {
        var notes = h.Errors.Count(RunNotice.IsNotice);
        var errors = h.Errors.Count - notes;
        return h.Kind switch
        {
            "sync" => Loc.Format("Cli.HistorySync", h.Target is null ? "" : " → " + h.Target, Loc.Plural("Unit.File", h.Packs), Loc.Plural("Unit.Mail", h.Added), errors),
            "dedup" => Loc.Plural("Cli.HistoryDedup", h.Duplicates, errors),
            "dedup-undo" => Loc.Plural("Cli.HistoryDedupUndo", h.Duplicates, errors),
            _ => Loc.Format("Cli.HistoryRun", h.Added, h.Duplicates, h.Deleted, errors),
        } + (notes > 0 ? Loc.Format("Cli.HistoryNotes", notes) : "");
    }
}
