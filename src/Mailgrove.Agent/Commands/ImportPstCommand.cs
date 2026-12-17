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
        /// <summary>Runs the import of <paramref name="path"/> into the archive of <paramref name="account"/> (an import entry's transient account, or an old account id).</summary>
        internal static async Task<int> ImportPst(string path, AccountSettings account, AppSettings settings, CompositionRoot root, ILog log, CancellationToken ct, CliContext? cli = null)
        {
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
    /// <summary>
    /// "import-pst": a one-time import of a PST file. It becomes an import entry in the settings (never an account), optionally with
    /// <c>--address</c>; the same file again continues where it stopped. <c>--analyze</c> only looks at the file (mails, size, folders,
    /// estimated time). <c>--account</c> (old form) imports into the archive of an existing account and changes nothing in the settings.
    /// </summary>
    public sealed class LegacyImportPstCommand : CliCommand
    {
        public override string Path => "import-pst";
        public override string PositionalHint => "<file>";
        public override int MinPositionals => 1;
        public override int MaxPositionals => 1;
        public override bool Cancellable => true;
        public override bool Hidden => true;
        public override IReadOnlyList<OptionSpec> Options { get; } = [new("account", "id"), new("address", "email"), new("analyze")];

        public override async Task<int> RunAsync(CliContext ctx)
        {
            var path = System.IO.Path.GetFullPath(ctx.Positional(0));
            if (!File.Exists(path)) return ctx.Fail("not-found", Loc.Format("Cli.PstNotFound", path));

            if (ctx.Flag("analyze"))
            {
                var a = await Mailgrove.Sources.Pst.PstAnalyzer.AnalyzeAsync(path, Mailgrove.Sources.Pst.PstAnalyzer.DefaultSampleSize, ctx.Ct);
                var estimate = ImportEstimate.From(a);
                return ctx.Emit(
                    new
                    {
                        analysis = new { mails = a.MailCount, bytes = a.TotalBytes, folders = a.FolderCount, sampleCount = a.SampleCount, sampleSeconds = a.SampleElapsed.TotalSeconds },
                        estimate = estimate is null ? null : new { lowSeconds = estimate.Low.TotalSeconds, highSeconds = estimate.High.TotalSeconds },
                    },
                    o => o.WriteLine(a.MailCount == 0 ? Loc.Get("Cli.ImportAnalysisEmpty") : ImportTexts.Analysis(a, estimate)));
            }

            AccountSettings account;
            if (ctx.Opt("account") is { } id)
            {
                var found = ctx.Settings.Accounts.FirstOrDefault(x => x.Id == id);
                if (found is null) return ctx.Fail("not-found", Loc.Format("Cli.AccountUnknown", id));
                account = found;
            }
            else
            {
                try
                {
                    var change = ConfigurationEdits.AddImport(ctx.Settings, path, ctx.Opt("address"));
                    ctx.Save(change.Settings);
                }
                catch (ConfigurationException ex) { return ctx.Fail(ex); }
                var entry = ctx.Settings.Imports.First(i => string.Equals(System.IO.Path.GetFullPath(i.PstFilePath), path, StringComparison.OrdinalIgnoreCase));
                if (!ctx.Json) ctx.Out.WriteLine(Loc.Format("Cli.ImportEntryUsed", entry.DisplayName, entry.EmailAddress ?? Loc.Get("Addr.OtherSources")));
                account = entry.ToAccount();
            }
            return await AgentProgram.ImportPst(path, account, ctx.Settings, ctx.Root, ctx.Log, ctx.Ct, ctx.Json ? ctx : null);
        }
    }
}
