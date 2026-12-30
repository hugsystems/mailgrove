using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>U6: the import queue. Shows what runs and what waits, with progress.</summary>
public sealed class ImportQueueCommand : CliCommand
{
    public override string Path => "import queue";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var snapshot = new ImportQueueStore(ctx.Settings.LocalDataDir).Read();
        var now = DateTimeOffset.UtcNow;
        var entries = snapshot.Entries.Select((e, i) => new
        {
            place = i + 1, id = e.ImportId, name = e.DisplayName, file = e.PstFilePath,
            addresses = e.Address is null ? [] : AddressGroups.ParseList(e.Address, out _) ?? [],
            state = e.State, processed = e.Processed, total = e.TotalMails, bytes = e.TotalBytes, percent = ImportQueueTexts.Percent(e),
            from = e.RangeFrom, to = e.RangeTo, message = e.Message,
        }).ToList();
        var workerRunning = ImportWorkerLock.IsHeld(ctx.Settings.LocalDataDir);
        return Task.FromResult(ctx.Emit(
            new { workerRunning, position = snapshot.BatchPosition, batchTotal = snapshot.BatchTotal, status = ImportQueueTexts.StatusLine(snapshot), damagedCopy = snapshot.DamagedCopy, entries },
            o =>
            {
                if (snapshot.DamagedCopy is { } copy) o.WriteLine(Loc.Format("Queue.Damaged", copy));
                if (entries.Count == 0) { o.WriteLine(Loc.Get("Cli.ImportQueueEmpty")); return; }
                o.WriteLine(ImportQueueTexts.StatusLine(snapshot));
                foreach (var (e, i) in snapshot.Entries.Select((e, i) => (e, i)))
                    o.WriteLine(Loc.Format("Cli.ImportQueueLine", i + 1, ImportQueueTexts.StateText(e.State), e.ImportId, e.DisplayName,
                        ImportQueueTexts.DetailLine(e, now)).TrimEnd());
            }));
    }
}

/// <summary>Cancels the import that runs now, or takes a waiting one out of the queue. What was archived stays; the PST file is never changed.</summary>
public sealed class ImportCancelCommand : CliCommand
{
    public override string Path => "import cancel";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var id = ctx.Positional(0);
        var removed = new ImportQueueStore(ctx.Settings.LocalDataDir).Remove(id);
        if (removed is null) return Task.FromResult(ctx.Fail("not-found", Loc.Format("Cli.ImportNotQueued", id)));
        return Task.FromResult(ctx.Emit(new { cancelled = removed.ImportId, wasRunning = removed.State == ImportQueueState.Running },
            o => o.WriteLine(Loc.Format("Cli.ImportCancelledQueue", removed.DisplayName))));
    }
}

public sealed class ImportPauseCommand : CliCommand
{
    public override string Path => "import pause";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var id = ctx.Positional(0);
        var store = new ImportQueueStore(ctx.Settings.LocalDataDir);
        if (!store.Pause(id))
            return Task.FromResult(ctx.Fail("not-found", Loc.Format("Cli.ImportNotQueued", id)));
        return Task.FromResult(ctx.Emit(new { paused = id }, o => o.WriteLine(Loc.Format("Cli.ImportPaused", store.Read().Find(id)?.DisplayName ?? id))));
    }
}

public sealed class ImportResumeCommand : CliCommand
{
    public override string Path => "import resume";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("no-worker")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var id = ctx.Positional(0);
        var store = new ImportQueueStore(ctx.Settings.LocalDataDir);
        if (!store.Resume(id))
            return Task.FromResult(ctx.Fail("not-found", Loc.Format("Cli.ImportNotQueued", id)));
        var started = !ctx.Flag("no-worker") && ImportWorkerLauncher.EnsureRunning(ctx.Settings.LocalDataDir, ctx.Opt("settings"));
        return Task.FromResult(ctx.Emit(new { resumed = id, workerStarted = started }, o => o.WriteLine(Loc.Format("Cli.ImportResumed", store.Read().Find(id)?.DisplayName ?? id))));
    }
}

/// <summary>Changes the address(es) of an import afterwards. The archive is untouched; the address view follows the settings.</summary>
public sealed class ImportSetCommand : CliCommand
{
    public override string Path => "import set";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("address", "email|none", Repeatable: true), new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var all = ctx.Invocation.GetAll("address");
        if (all.Count == 0) return Task.FromResult(ctx.Usage(Loc.Get("Cli.ImportSetNeedsAddress")));
        var id = ctx.Positional(0);
        var text = all.Count == 1 && all[0].Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? null : string.Join(',', all);
        try
        {
            var change = ConfigurationEdits.SetImportAddress(ctx.Settings, id, text);
            var entry = change.Settings.Imports.First(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            var joined = AddressGroups.JoinList(entry.AllAddresses);
            var queue = new ImportQueueStore(ctx.Settings.LocalDataDir);
            var code = ctx.Apply(change, new { id = entry.Id, addresses = entry.AllAddresses },
                o => o.WriteLine(Loc.Format("Cli.ImportAddressSet", entry.DisplayName, joined.Length == 0 ? Loc.Get("Addr.OtherSources") : joined)));
            if (code == ExitCodes.Ok && !ctx.Flag("dry-run")) queue.SetAddress(entry.Id, joined.Length == 0 ? null : joined);
            return Task.FromResult(code);
        }
        catch (ConfigurationException ex) { return Task.FromResult(ctx.Fail(ex)); }
    }
}

/// <summary>
/// Works through the import queue (started in the background by the app and by <c>import-pst --queue</c>). One worker per data folder; a
/// second one ends at once. Not for typing by hand, but it works from a terminal too and ends when the queue is done.
/// </summary>
public sealed class ImportWorkerCommand : CliCommand
{
    public override string Path => "import worker";
    public override bool Hidden => true;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        ConsoleWindow.HideIfOwned();
        var dir = ctx.Settings.LocalDataDir;
        var worker = new ImportQueueWorker(new ImportQueueStore(dir), new FileImportYield(dir), (entry, progress, ct) => RunItemAsync(ctx, entry, progress, ct), ctx.Log);
        var result = await worker.RunAsync(ctx.Ct);
        if (result.AlreadyRunning)
            return ctx.Emit(new { alreadyRunning = true }, o => o.WriteLine(Loc.Get("Cli.ImportWorkerBusy")));
        return ctx.Emit(new { alreadyRunning = false, completed = result.Completed, stopped = result.Parked },
            o => o.WriteLine(Loc.Format("Cli.ImportWorkerDone", result.Completed, result.Parked)), result.Parked > 0 ? ExitCodes.Partial : ExitCodes.Ok);
    }

    private static Task<CoordinatorResult> RunItemAsync(CliContext ctx, ImportQueueEntry queued, IProgress<RunProgress> progress, CancellationToken ct)
    {
        // The settings are read again for every import: the address may have been changed while it waited.
        var settings = ctx.SettingsFile.Load();
        var entry = settings.Imports.FirstOrDefault(i => i.Id.Equals(queued.ImportId, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            // The import was removed from the settings while it waited: it leaves the queue, nothing to run.
            new ImportQueueStore(settings.LocalDataDir).Remove(queued.ImportId);
            return Task.FromResult(new CoordinatorResult(CoordinatorOutcome.Skipped, null, Loc.Format("Cfg.ImportUnknown", queued.ImportId)));
        }
        return AgentProgram.RunImportCoordinatedAsync(entry.PstFilePath, entry.ToAccount(), settings, ctx.Root, ctx.Log, ct, progress, queued.RangeFrom, queued.RangeTo);
    }
}
