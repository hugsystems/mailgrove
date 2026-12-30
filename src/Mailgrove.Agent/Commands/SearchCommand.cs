using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent
{
    public static partial class AgentProgram
    {
        internal static string? IndexProblem(AppSettings settings) =>
            File.Exists(RealBackend.IndexPath(settings.LocalDataDir)) ? null : Loc.Get("Cli.IndexMissing");

        private static async Task<int> Search(ParsedCommand cmd, AppSettings settings, CompositionRoot root, CancellationToken ct)
        {
            using var index = root.CreateIndex(settings);
            var error = JsonCommands.TryBuildQuery(cmd, 20, out var query);
            if (error is not null)
            {
                Console.Error.WriteLine(error);
                return 2;
            }
            var result = await index.SearchAsync(query, ct);
            Console.WriteLine(Loc.Format("Cli.SearchSummary", result.TotalCount, result.Elapsed.TotalMilliseconds.ToString("F0", Loc.Culture)));
            if (Mailgrove.Engine.ArchiveChangeNotice.Text(settings.LocalDataDir) is { } note) Console.Error.WriteLine(Loc.Format("Cli.Note", note));
            foreach (var hit in result.Hits)
            {
                var e = hit.Message.Envelope;
                Console.WriteLine($"{e.Date:yyyy-MM-dd}  {e.AccountId}/{e.FolderPath}  {e.From}  {e.Subject}  [{hit.Message.Sha256[..Math.Min(12, hit.Message.Sha256.Length)]}]");
            }
            return 0;
        }

        internal static Task<int> SearchMain(ParsedCommand cmd, AppSettings settings, CompositionRoot root, TextWriter output, CancellationToken ct) =>
            cmd.Flag("json")
                ? JsonCommands.SearchAsync(cmd, () => root.CreateIndex(settings), IndexProblem(settings), output, ct, Mailgrove.Engine.ArchiveChangeNotice.Text(settings.LocalDataDir))
                : Search(cmd, settings, root, ct);
    }
}

namespace Mailgrove.Agent.Commands
{
    /// <summary>Searches the index. --json: one object (schema 1) with hits, snippets and SHA-256 values; also used by the Outlook add-in.</summary>
    public sealed class SearchCliCommand : CliCommand
    {
        public override string Path => "search";
        public override string PositionalHint => "\"<query>\"";
        public override int MinPositionals => 1;
        public override int MaxPositionals => 50;
        public override bool Cancellable => false;
        public override IReadOnlyList<OptionSpec> Options { get; } =
            [new("limit", "n"), new("account", "id"), new("folder", "path"), new("from", "YYYY-MM-DD"), new("to", "YYYY-MM-DD")];

        public override Task<int> RunAsync(CliContext ctx) => AgentProgram.SearchMain(ctx.Invocation.ToParsed("search"), ctx.Settings, ctx.Root, ctx.Out, ctx.Ct);
    }
}
