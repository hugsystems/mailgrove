using Mailgrove.Agent.Cli;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent
{
    public static partial class AgentProgram
    {
        private static ArchiveRunner CreateRunner(AppSettings settings, CompositionRoot root, ILog log, IArchiveStore store, ISearchIndex index) =>
            new(store, index, root.CreateParser(), root.CreateSources(settings), settings.LocalDataDir,
                new RunnerOptions { FlushEveryBytes = settings.PackTargetBytes }, TimeProvider.System, log);

        internal static RunCoordinator CreateCoordinator(AppSettings settings, CompositionRoot root, ILog log, IArchiveStore store, ISearchIndex index) =>
            new(settings, CreateRunner(settings, root, log, store, index),
                new RunStatusStore(settings.LocalDataDir, log), new RunHistory(settings.LocalDataDir),
                () => root.AnyStorageReachable(settings),
                () => SingleInstance.TryAcquire(), TimeProvider.System, log, store as Mailgrove.Store.IReplicaStore,
                new FileImportYield(settings.LocalDataDir));

        /// <summary>Archive run. <paramref name="cli"/> set = --json (one object instead of text).</summary>
        internal static async Task<int> RunCommand(ParsedCommand cmd, AppSettings settings, CompositionRoot root, ILog log, CancellationToken ct, CliContext? cli = null)
        {
            await using var store = root.CreateStore(settings);
            using var index = root.CreateIndex(settings);
            var coordinator = CreateCoordinator(settings, root, log, store, index);

            var result = await coordinator.RunAsync(new RunRequest
            {
                AccountId = cmd.Option("account"),
                Scheduled = cmd.Flag("scheduled"),
                DryRunDelete = cmd.Flag("dry-run-delete"),
            }, ct);
            return Report(result, cmd.Flag("dry-run-delete"), cli, "Cli.RunCancelled");
        }

        /// <summary>An entry of a run for people: what the run only wants to say is a note, not an error.</summary>
        internal static string EntryLine(string entry) =>
            RunNotice.IsNotice(entry) ? Loc.Format("Cli.Note", RunNotice.TextOf(entry)) : Loc.Format("Cli.Error", entry);

        /// <summary>Prints the outcome of a run or import in the text or JSON form and returns the exit code.</summary>
        public static int Report(CoordinatorResult result, bool dryRunDelete, CliContext? cli, string cancelledKey)
        {
            var s = result.Report?.Summary;
            switch (result.Outcome)
            {
                case CoordinatorOutcome.Skipped:
                    if (cli is { Json: true }) return cli.Emit(new { outcome = "skipped", message = result.Message }, _ => { });
                    Console.WriteLine(Loc.Format("Cli.Skipped", result.Message));
                    return 0;
                case CoordinatorOutcome.AlreadyRunning:
                    if (cli is { Json: true }) return cli.Fail("already-running", result.Message ?? "", ExitCodes.Partial);
                    Console.Error.WriteLine(result.Message);
                    return 3;
                case CoordinatorOutcome.ShareUnreachable:
                    if (cli is { Json: true }) return cli.Fail("share-unreachable", result.Message ?? "", ExitCodes.StorageUnreachable);
                    Console.Error.WriteLine(result.Message);
                    return 4;
                case CoordinatorOutcome.Cancelled:
                    if (cli is { Json: true }) return cli.Fail("cancelled", Loc.Get(cancelledKey), ExitCodes.Cancelled);
                    Console.Error.WriteLine(Loc.Get(cancelledKey));
                    return 130;
            }

            var ok = result.Outcome == CoordinatorOutcome.Completed;
            if (cli is { Json: true })
                return cli.Emit(new
                {
                    outcome = result.Outcome.ToString().ToLowerInvariant(), ok, added = s?.Added ?? 0, duplicates = s?.Duplicates ?? 0, deleted = s?.Deleted ?? 0,
                    wouldDelete = dryRunDelete ? result.Report?.WouldDelete : null, errors = s?.Errors ?? [], message = result.Message,
                }, _ => { }, ok ? 0 : 1);

            if (s is not null)
            {
                Console.WriteLine(Loc.Format("Cli.RunSummary", s.Added, s.Duplicates, s.Deleted) +
                                  (dryRunDelete ? ", " + Loc.Format("Cli.RunDryDelete", result.Report!.WouldDelete) : ""));
                foreach (var e in s.Errors) Console.Error.WriteLine(EntryLine(e));
            }
            else if (result.Message is not null)
            {
                Console.Error.WriteLine(result.Message);
            }
            return ok ? 0 : 1;
        }
    }
}

namespace Mailgrove.Agent.Commands
{
    public sealed class RunCliCommand : CliCommand
    {
        public override string Path => "run";
        public override bool Cancellable => true;
        public override IReadOnlyList<OptionSpec> Options { get; } = [new("account", "id"), new("scheduled"), new("dry-run-delete")];

        public override async Task<int> RunAsync(CliContext ctx)
        {
            if (ctx.Flag("scheduled")) ConsoleWindow.HideIfOwned();
            if (ctx.Opt("account") is { } id && ctx.Settings.Accounts.All(a => !a.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                return ctx.Fail("not-found", Loc.Format("Cli.AccountUnknown", id));
            try { return await AgentProgram.RunCommand(ctx.Invocation.ToParsed("run"), ctx.Settings, ctx.Root, ctx.Log, ctx.Ct, ctx.Json ? ctx : null); }
            finally
            {
                // An import that a crash or a reboot interrupted goes on without anybody opening the app. After the run, so that they do not compete for the lock.
                if (ctx.Flag("scheduled") && ctx.Platform.EnsureImportWorker(ctx.Settings.LocalDataDir, ctx.Opt("settings")))
                    ctx.Log.Info("The import queue had work and no worker: started one.");
            }
        }
    }
}
