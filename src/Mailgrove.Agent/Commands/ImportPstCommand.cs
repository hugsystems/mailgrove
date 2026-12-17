using System.Security.Cryptography;
using System.Text;
using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent
{
    public static partial class AgentProgram
    {
        internal static async Task<int> ImportPst(ParsedCommand cmd, AppSettings settings, CompositionRoot root, ILog log, CancellationToken ct, CliContext? cli = null)
        {
            var path = Path.GetFullPath(cmd.Positional!);
            if (!File.Exists(path))
            {
                if (cli is { Json: true }) return cli.Fail("not-found", Loc.Format("Cli.PstNotFound", path));
                Console.Error.WriteLine(Loc.Format("Cli.PstNotFound", path));
                return 1;
            }
            var account = settings.Accounts.FirstOrDefault(a => a.Id == cmd.Option("account"));
            if (account is null)
            {
                if (cli is { Json: true }) return cli.Fail("not-found", Loc.Format("Cli.AccountUnknown", cmd.Option("account")));
                Console.Error.WriteLine(Loc.Format("Cli.AccountUnknown", cmd.Option("account")));
                return 1;
            }

            await using var store = root.CreateStore(settings);
            using var index = root.CreateIndex(settings);
            var coordinator = CreateCoordinator(settings, root, log, store, index);

            // Classic Outlook available: through Outlook (lossless .msg), otherwise rebuilt from the file (.eml); see Settings "PstImport".
            var (importAccount, suffix) = RealBackend.PlanImportAccount(account, path, settings.PstImport, RealBackend.ClassicOutlookInstalled());
            // Own cursor key: an import must never move the live cursor of the account. Never deletes from the source.
            var key = $"{account.Id}.pst-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..8].ToLowerInvariant()}{suffix}";
            // Writes status.json and the run history like "run".
            var outcome = await coordinator.RunImportAsync(importAccount,
                new AccountRunOptions { CursorKey = key, IgnoreRetention = true, AllowDelete = false },
                ct, new ConsoleProgress(cli is { Json: true }));
            if (cli is not { Json: true }) Console.WriteLine();
            return Report(outcome, false, cli, "Cli.ImportCancelled");
        }
    }
}

namespace Mailgrove.Agent.Commands
{
    /// <summary>The first flat name "import-pst": a one-off import of a PST file into an existing account's archive, without changing the account.</summary>
    public sealed class LegacyImportPstCommand : CliCommand
    {
        public override string Path => "import-pst";
        public override string PositionalHint => "<file>";
        public override int MinPositionals => 1;
        public override int MaxPositionals => 1;
        public override bool Cancellable => true;
        public override bool Hidden => true;
        public override IReadOnlyList<OptionSpec> Options { get; } = [new("account", "id")];

        public override Task<int> RunAsync(CliContext ctx)
        {
            if (ctx.Opt("account") is null) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--account")));
            return AgentProgram.ImportPst(ctx.Invocation.ToParsed("import-pst"), ctx.Settings, ctx.Root, ctx.Log, ctx.Ct, ctx.Json ? ctx : null);
        }
    }
}
