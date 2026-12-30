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
        internal static async Task<int> ImportPst(string path, AccountSettings account, AppSettings settings, CompositionRoot root, ILog log, CancellationToken ct, CliContext? cli = null,
            DateOnly? from = null, DateOnly? to = null)
        {
            var outcome = await RunImportCoordinatedAsync(path, account, settings, root, log, ct, new ConsoleProgress(cli is { Json: true }), from, to);
            if (cli is not { Json: true }) Console.WriteLine();
            return Report(outcome, false, cli, "Cli.ImportCancelled");
        }

        /// <summary>
        /// One import run with the run lock, status.json and the run history (<see cref="RunCoordinator.RunImportAsync"/>). The blocking
        /// <c>import-pst</c> and the queue worker both go through here, so they cannot differ.
        /// </summary>
        internal static async Task<CoordinatorResult> RunImportCoordinatedAsync(string path, AccountSettings account, AppSettings settings, CompositionRoot root, ILog log,
            CancellationToken ct, IProgress<RunProgress>? progress, DateOnly? from = null, DateOnly? to = null)
        {
            await using var store = root.CreateStore(settings);
            using var index = root.CreateIndex(settings);
            var coordinator = CreateCoordinator(settings, root, log, store, index);

            // Classic Outlook available: through Outlook (lossless .msg), otherwise rebuilt from the file (.eml); see Settings "PstImport".
            var (importAccount, suffix) = RealBackend.PlanImportAccount(account, path, settings.PstImport, RealBackend.ClassicOutlookInstalled());
            // Own cursor key: an import must never move the live cursor of the account. Never deletes from the source.
            var key = $"{account.Id}.pst-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..8].ToLowerInvariant()}{suffix}";
            // A time range has its own cursor: the mails outside it are read past, and a later import of the whole file must see them again.
            // What another range of the same file has archived is recognised by its source map (see ArchiveRunner).
            key = SourceMap.RangeKey(key, from, to);
            // Writes status.json and the run history like "run".
            return await coordinator.RunImportAsync(importAccount,
                new AccountRunOptions { CursorKey = key, IgnoreRetention = true, AllowDelete = false, OnlyFrom = from is { } f ? SearchOperators.DayStart(f) : null,
                    OnlyBefore = to is { } t && SearchOperators.DayEnd(t) is var end && end < DateTimeOffset.MaxValue ? end.AddSeconds(1) : null },
                ct, progress);
        }

    }
}

namespace Mailgrove.Agent.Commands
{
    /// <summary>
    /// "import-pst": a one-time import of a PST file. It becomes an import entry in the settings (never an account), optionally with
    /// <c>--address</c> (repeatable, or "a@x.com,b@x.com"); the same file again continues where it stopped. <c>--queue</c> (U6) puts it in the
    /// import queue and returns at once; the queue worker runs the imports one after the other in the background. Without it the import runs
    /// here and now, as before. <c>--analyze</c> only looks at the file (mails, size, folders,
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
        public override IReadOnlyList<OptionSpec> Options { get; } = [new("account", "id"), new("address", "email", Repeatable: true), new("analyze"), new("queue"), new("no-worker"), new("from", "YYYY-MM-DD"), new("to", "YYYY-MM-DD")];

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

            if (!TryDay(ctx.Opt("from"), out var rangeFrom) || !TryDay(ctx.Opt("to"), out var rangeTo)) return ctx.Usage(Loc.Get("Cli.FromDate"));
            var address = ctx.Invocation.GetAll("address") is { Count: > 0 } all ? string.Join(',', all) : null;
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
                    var change = ConfigurationEdits.AddImport(ctx.Settings, path, address);
                    ctx.Save(change.Settings);
                }
                catch (ConfigurationException ex) { return ctx.Fail(ex); }
                var entry = ctx.Settings.Imports.First(i => string.Equals(System.IO.Path.GetFullPath(i.PstFilePath), path, StringComparison.OrdinalIgnoreCase));
                if (ctx.Flag("queue")) return Enqueue(ctx, entry, rangeFrom, rangeTo);
                if (!ctx.Json) ctx.Out.WriteLine(Loc.Format("Cli.ImportEntryUsed", entry.DisplayName, entry.AllAddresses.Count == 0 ? Loc.Get("Addr.OtherSources") : AddressGroups.JoinList(entry.AllAddresses)));
                account = entry.ToAccount();
            }
            if (ctx.Flag("queue")) return ctx.Usage(Loc.Get("Cli.ImportQueueNeedsEntry"));
            return await AgentProgram.ImportPst(path, account, ctx.Settings, ctx.Root, ctx.Log, ctx.Ct, ctx.Json ? ctx : null, rangeFrom, rangeTo);
        }

        /// <summary>Puts the import at the end of the queue and starts the worker if none runs (not with --no-worker).</summary>
        private static int Enqueue(CliContext ctx, ImportEntry entry, DateOnly? from, DateOnly? to)
        {
            var store = new ImportQueueStore(ctx.Settings.LocalDataDir);
            var result = store.Enqueue(entry.Id, entry.PstFilePath, entry.DisplayName, AddressGroups.JoinList(entry.AllAddresses) is { Length: > 0 } a ? a : null, rangeFrom: from, rangeTo: to);
            var (queued, added) = (result.Entry, result.Added);
            if (result.RefusedRunning) return ctx.Fail("already-running", Loc.Format("Cli.ImportRunningOtherRange", queued.DisplayName, queued.ImportId), ExitCodes.Partial);
            var snapshot = store.Read();
            if (snapshot.DamagedCopy is { } copy && !ctx.Json) ctx.Err.WriteLine(Loc.Format("Cli.Note", Loc.Format("Queue.Damaged", copy)));
            var place = snapshot.Entries.ToList().FindIndex(e => e.ImportId == queued.ImportId) + 1;
            var started = !ctx.Flag("no-worker") && ImportWorkerLauncher.EnsureRunning(ctx.Settings.LocalDataDir, ctx.Opt("settings"));
            return ctx.Emit(new { queued = true, added, rangeChanged = result.RangeChanged, id = queued.ImportId, name = queued.DisplayName, place, total = snapshot.Entries.Count, workerStarted = started },
                o => o.WriteLine(Loc.Format(added ? "Cli.ImportQueued" : result.RangeChanged ? "Cli.ImportRangeChanged" : "Cli.ImportQueuedAlready", queued.DisplayName, place, snapshot.Entries.Count)));
        }

        internal static bool TryDay(string? text, out DateOnly? day)
        {
            day = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!SearchOperators.TryParseDay(text, out var d)) return false;
            day = d;
            return true;
        }
    }
}
