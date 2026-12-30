using Mailgrove.Contracts;
using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent
{
    public static partial class AgentProgram
    {
        internal static async Task<int> RebuildIndex(AppSettings settings, CompositionRoot root, ILog log, CancellationToken ct, CliContext? cli = null)
        {
            using var gate = SingleInstance.TryAcquire();
            if (gate is null)
            {
                if (cli is { Json: true }) return cli.Fail("already-running", Loc.Get("Run.AlreadyRunning"), ExitCodes.Partial);
                Console.Error.WriteLine(Loc.Get("Run.AlreadyRunning"));
                return 3;
            }
            await using var store = root.CreateStore(settings);
            using var index = root.CreateIndex(settings);
            var result = await new IndexRebuilder(store, index, root.CreateParser(), log: log)
                .RebuildAsync(new ConsoleProgress(cli is { Json: true }), ct);
            ArchiveChangeNotice.Clear(settings.LocalDataDir);
            if (cli is { Json: true })
                return cli.Emit(new { ok = result.Errors.Count == 0, added = result.Added, located = result.Located, tombstoned = result.Tombstoned, errors = result.Errors.Take(100).ToList() },
                    _ => { }, result.Errors.Count == 0 ? 0 : 1);
            Console.WriteLine();
            Console.WriteLine(Loc.Format("Cli.IndexRebuilt", result.Added, result.Located, result.Tombstoned, result.Errors.Count));
            foreach (var e in result.Errors.Take(100)) Console.Error.WriteLine(Loc.Format("Cli.Error", e));
            return result.Errors.Count == 0 ? 0 : 1;
        }
    }
}

namespace Mailgrove.Agent.Commands
{
    /// <summary>Rebuilds the search index from the archive. The progress lines ("RebuildIndex: 1234") are what the app shows.</summary>
    public sealed class IndexRebuildCommand : CliCommand
    {
        public override string Path => "index rebuild";
        public override bool Cancellable => true;
        public override Task<int> RunAsync(CliContext ctx) => AgentProgram.RebuildIndex(ctx.Settings, ctx.Root, ctx.Log, ctx.Ct, ctx.Json ? ctx : null);
    }

    /// <summary>The first flat name "rebuild-index".</summary>
    public sealed class LegacyRebuildIndexCommand : CliCommand
    {
        public override string Path => "rebuild-index";
        public override bool Cancellable => true;
        public override bool Hidden => true;
        public override Task<int> RunAsync(CliContext ctx) => AgentProgram.RebuildIndex(ctx.Settings, ctx.Root, ctx.Log, ctx.Ct, ctx.Json ? ctx : null);
    }
}
