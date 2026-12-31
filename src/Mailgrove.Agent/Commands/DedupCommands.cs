using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// "dedup": finds emails that are in the archive more than once (the same content from several accounts or PST files). Without <c>--apply</c> it only
/// counts. See <see cref="ArchiveDeduplicator"/>.
/// </summary>
public sealed class DedupCommand : CliCommand
{
    public override string Path => "dedup";
    public override bool Cancellable => true;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("apply"), new("source", "id", Repeatable: true), new("report", "file")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var request = new DedupRequest
        {
            Apply = ctx.Flag("apply"),
            Sources = ctx.Invocation.GetAll("source").Distinct(StringComparer.Ordinal).ToList(),
            ReportPath = ctx.Opt("report") is { } file ? System.IO.Path.GetFullPath(file) : null,
        };
        var result = await WithDeduplicatorAsync(ctx, readOnly: !request.Apply, d => d.RunAsync(request, new ConsoleReport(ctx), ctx.Ct));
        return Emit(ctx, result, request.Apply ? Applied : Counted);
    }

    internal static async Task<T> WithDeduplicatorAsync<T>(CliContext ctx, bool readOnly, Func<ArchiveDeduplicator, Task<T>> work)
    {
        await using var store = readOnly ? ctx.Root.CreateReadOnlyStore(ctx.Settings) : ctx.Root.CreateStore(ctx.Settings);
        using var index = ctx.Root.CreateIndex(ctx.Settings);
        return await work(new ArchiveDeduplicator(ctx.Settings, store, index, ctx.Root.CreateParser(), ArchiveLocks.TryForDedup, log: ctx.Log));
    }

    internal static int Emit(CliContext ctx, DedupResult result, Action<CliContext, DedupReport> human)
    {
        var (exit, code) = result.Outcome switch
        {
            DedupOutcome.Completed => (ExitCodes.Ok, ""),
            DedupOutcome.CompletedWithErrors => (ExitCodes.Partial, "partial"),
            DedupOutcome.AlreadyRunning => (ExitCodes.Partial, "already-running"),
            DedupOutcome.StorageUnreachable => (ExitCodes.StorageUnreachable, "share-unreachable"),
            DedupOutcome.Refused => (ExitCodes.Error, "blocked"),
            DedupOutcome.Cancelled => (ExitCodes.Cancelled, "cancelled"),
            _ => (ExitCodes.Error, "failed"),
        };
        if (ctx.Json)
        {
            var r = result.Report;
            ctx.Out.WriteLine(CliContext.ToJsonLine(new
            {
                ok = exit == 0, run = r?.RunId, messages = r?.Messages ?? 0, duplicates = r?.Duplicates ?? 0, duplicateBytes = r?.DuplicateBytes ?? 0, different = r?.Different ?? 0,
                unclear = r?.Unclear ?? 0, changed = r?.Hidden ?? 0, notConfirmed = r?.NotConfirmed ?? 0, report = r?.ReportPath,
                sources = (r?.Sources ?? []).Select(s => new { id = s.Source, duplicates = s.Duplicates, bytes = s.Bytes }).ToList(),
                kinds = (r?.Kinds ?? []).Select(k => new { result = k.Result, reason = k.Reason, count = k.Count }).ToList(),
                error = exit == 0 ? null : new { code, message = result.Message ?? "" },
            }));
            return exit;
        }
        if (result.Report is { } report) human(ctx, report);
        if (result.Message is not null && exit == 0) ctx.Warn(result.Message);
        else if (exit != 0) ctx.Err.WriteLine(Loc.Format("Cli.Error", result.Message));
        return exit;
    }

    private static void Counted(CliContext ctx, DedupReport r)
    {
        Totals(ctx, r);
        ctx.Out.WriteLine(Loc.Get(r.Duplicates > 0 ? "Cli.DedupDryRun" : "Cli.DedupNone"));
    }

    private static void Applied(CliContext ctx, DedupReport r)
    {
        Totals(ctx, r);
        if (r.RunId is null) return;
        ctx.Out.WriteLine(Loc.Plural("Cli.DedupHidden", r.Hidden));
        if (r.Hidden > 0) ctx.Out.WriteLine(Loc.Format("Cli.DedupUndoHint", "mailgrove dedup undo " + r.RunId));
    }

    private static void Totals(CliContext ctx, DedupReport r)
    {
        ctx.Out.WriteLine(Loc.Format("Cli.DedupMessages", r.Messages));
        ctx.Out.WriteLine(Loc.Format("Cli.DedupPairs", r.Duplicates, AgentProgram.ByteText(r.DuplicateBytes)));
        foreach (var s in r.Sources) ctx.Out.WriteLine("  " + Loc.Format("Cli.DedupSource", Name(ctx, s.Source), s.Duplicates, AgentProgram.ByteText(s.Bytes)));
        ctx.Out.WriteLine(Loc.Format("Cli.DedupDifferent", r.Different));
        Kinds(ctx, r, "different");
        ctx.Out.WriteLine(Loc.Format("Cli.DedupUnclear", r.Unclear));
        Kinds(ctx, r, "unclear");
        if (r.ReportPath is not null) ctx.Out.WriteLine(Loc.Format("Cli.DedupReport", r.ReportPath));
    }

    /// <summary>What keeps them apart: the part of the email or the name of a property, never a value.</summary>
    private static void Kinds(CliContext ctx, DedupReport r, string result)
    {
        foreach (var k in r.Kinds.Where(k => k.Result == result))
        {
            var key = "Dedup.Reason." + k.Reason;   // one key per reason (DedupCliTests checks them); the name of a property shows as it is
            var known = Loc.Get(key);
            ctx.Out.WriteLine($"  {(known.StartsWith('[') ? k.Reason : known)}: {k.Count.ToString("N0", Loc.Culture)}");
        }
    }

    private static string Name(CliContext ctx, string id)
    {
        var name = ctx.Settings.Accounts.FirstOrDefault(a => a.Id == id)?.DisplayName ?? ctx.Settings.Imports.FirstOrDefault(i => i.Id == id)?.DisplayName;
        return string.IsNullOrWhiteSpace(name) || name == id ? id : $"{name} ({id})";
    }

    /// <summary>One line per second and one at the end of a phase.</summary>
    internal sealed class ConsoleReport(CliContext ctx) : IProgress<DedupProgress>
    {
        public void Report(DedupProgress p)
        {
            if (ctx.Json) return;
            var left = p.SecondsRemaining is { } s ? Loc.Format("Cli.DedupLeft", AgentProgram.DurationText(TimeSpan.FromSeconds(s))) : "";
            var percent = (p.Total > 0 ? Math.Min(100, p.Done * 100.0 / p.Total) : 100).ToString("0", Loc.Culture);
            ctx.Out.WriteLine(p.Phase switch
            {
                "read" => Loc.Format("Cli.DedupReading", p.Messages),
                "compare" => Loc.Format("Cli.DedupComparing", p.Messages, AgentProgram.ByteText(p.Done), AgentProgram.ByteText(p.Total), percent) + left,
                "apply" => Loc.Format("Cli.DedupApplying", p.Messages, percent) + left,
                _ => Loc.Format("Cli.DedupUndoing", p.Messages, p.Total) + left,
            });
        }
    }
}

/// <summary>"dedup undo": shows the emails again that one run hid.</summary>
public sealed class DedupUndoCommand : CliCommand
{
    public override string Path => "dedup undo";
    public override string PositionalHint => "<run-id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override bool Cancellable => true;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var result = await DedupCommand.WithDeduplicatorAsync(ctx, readOnly: false, d => d.UndoAsync(ctx.Positional(0), new DedupCommand.ConsoleReport(ctx), ctx.Ct));
        return DedupCommand.Emit(ctx, result, (c, r) => c.Out.WriteLine(Loc.Plural("Cli.DedupShown", r.Hidden)));
    }
}

/// <summary>"dedup runs": the runs that still hide emails, with the id for "dedup undo".</summary>
public sealed class DedupRunsCommand : CliCommand
{
    public override string Path => "dedup runs";
    public override bool Cancellable => true;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var runs = await DedupCommand.WithDeduplicatorAsync(ctx, readOnly: true, d => d.ListRunsAsync(ctx.Ct));
        if (runs is null) return ctx.Fail("already-running", Loc.Get("Dedup.AlreadyRunning"), ExitCodes.Partial);
        return ctx.Emit(new { runs = runs.Select(r => new { id = r.RunId, hidden = r.Hidden, bytes = r.Bytes }).ToList() }, o =>
        {
            if (runs.Count == 0) o.WriteLine(Loc.Get("Cli.DedupNoRuns"));
            foreach (var r in runs) o.WriteLine($"{r.RunId}  {Loc.Plural("Unit.Mail", r.Hidden)}, {AgentProgram.ByteText(r.Bytes)}");
        });
    }
}
