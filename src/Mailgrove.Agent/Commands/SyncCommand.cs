using Mailgrove.Localization;
using System.Globalization;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;

namespace Mailgrove.Agent
{
    // "sync", "verify" and "status" with one entry per storage target (package S2).
    public static partial class AgentProgram
    {
            /// <summary>Test aid: pause after each copied pack, so a cancel in the middle of a sync is reproducible.</summary>
        public const string SyncPackDelayEnvironmentVariable = "MAILGROVE_SYNC_PACK_DELAY_MS";

        internal static async Task<int> SyncMain(ParsedCommand cmd, AppSettings settings, CompositionRoot root, ILog log, CancellationToken ct)
        {
            // Look at the arguments first: connecting the targets (SMB logon) is not needed for a typo.
            if (SyncArgumentError(cmd, settings) is { } error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            await using var store = root.CreateStore(settings);
            return await SyncCommand(cmd, settings, store as IReplicaStore, log, ct, Console.Out, Console.Error);
        }

        internal static string? SyncArgumentError(ParsedCommand cmd, AppSettings settings)
        {
            if (cmd.Option("storage") is not { } id) return null;
            var target = settings.Storages.FirstOrDefault(t => t.Id == id);
            if (target is null && settings.ActiveStorages().All(t => t.Id != id)) return Loc.Format("Cli.StorageUnknownId", id);
            if (target is { Enabled: false }) return Loc.Format("Cli.StorageDisabled", id);
            return null;
        }

        /// <summary>
        /// "sync": copies the packs a target lacks from a target that has them (read back, journal per pack, resumable), under the
        /// run lock. Exit codes: 0 ok, 1 errors (a pack stays missing), 2 usage, 3 another run holds the lock, 4 target unreachable, 130 cancelled.
        /// </summary>
        public static async Task<int> SyncCommand(ParsedCommand cmd, AppSettings settings, IReplicaStore? store, ILog log, CancellationToken ct,
            TextWriter output, TextWriter error, Func<IDisposable?>? acquireLock = null, Action<SyncReport?>? onReport = null)
        {
            if (SyncArgumentError(cmd, settings) is { } argumentError)
            {
                error.WriteLine(argumentError);
                return 1;
            }
            if (store is null)
            {
                error.WriteLine(Loc.Get("Cli.NoSync"));
                return 1;
            }

            var dryRun = cmd.Flag("dry-run");
            var request = new SyncRequest { TargetId = cmd.Option("storage"), DryRun = dryRun };
            if (int.TryParse(Environment.GetEnvironmentVariable(SyncPackDelayEnvironmentVariable), out var delayMs) && delayMs > 0)
                request = request with { PackDelay = TimeSpan.FromMilliseconds(delayMs) };

            var coordinator = new SyncCoordinator(settings, store, new RunStatusStore(settings.LocalDataDir, log), new RunHistory(settings.LocalDataDir),
                acquireLock ?? (() => SingleInstance.TryAcquire()), TimeProvider.System, log);
            var result = await coordinator.RunAsync(request, ct, dryRun ? null : new SyncConsoleProgress(output));
            onReport?.Invoke(result.Report);

            switch (result.Outcome)
            {
                case CoordinatorOutcome.AlreadyRunning:
                    error.WriteLine(result.Message);
                    return 3;
                case CoordinatorOutcome.Cancelled:
                    PrintSyncResult(result.Report, output);
                    error.WriteLine(Loc.Get("Cli.SyncCancelled"));
                    return 130;
                case CoordinatorOutcome.Failed:
                    error.WriteLine(Loc.Format("Cli.Error", result.Message));
                    return 1;
            }

            if (result.Report is { } report)
            {
                if (dryRun) output.WriteLine(Loc.Get("Cli.DryRun"));
                PrintSyncResult(report, output);
                foreach (var t in report.Targets)
                {
                    if (t.Error is not null) error.WriteLine(Loc.Format("Cli.Error", $"{t.Target.DisplayName}: {t.Error}"));
                    foreach (var f in t.Failed) error.WriteLine(Loc.Format("Cli.Error", $"{t.Target.DisplayName}: " + Loc.Format("Cli.StillMissing", f)));
                }
            }
            return result.Outcome switch
            {
                CoordinatorOutcome.Completed => 0,
                CoordinatorOutcome.ShareUnreachable => 4,
                _ => 1,
            };
        }

        private static void PrintSyncResult(SyncReport? report, TextWriter output)
        {
            if (report is null) return;
            foreach (var t in report.Targets)
            {
                var name = t.Target.DisplayName;
                if (t.Error is not null) continue;
                if (t.PacksMissing == 0)
                {
                    output.WriteLine(Loc.Format("Cli.SyncComplete", name));
                    continue;
                }
                // IMAP target (A3): the unit is the mail copy in a folder, not a pack.
                if (t.Target.IsImap)
                {
                    if (report.DryRun)
                    {
                        output.WriteLine(Loc.Format("Cli.SyncImapMissing", name, Plural(t.PacksMissing, "Unit.Mail"), ByteText(t.BytesMissing), t.MessagesMissing));
                        foreach (var p in t.Planned) output.WriteLine("  " + p);
                    }
                    else
                    {
                        output.WriteLine(Loc.Format("Cli.SyncImapCopied", name, t.PacksCopied, Plural(t.PacksMissing, "Unit.Mail"), ByteText(t.BytesCopied)) +
                                         (t.Cancelled ? ", " + Loc.Get("Cli.CancelledWord") : ""));
                    }
                    continue;
                }
                if (report.DryRun)
                {
                    output.WriteLine(Loc.Format("Cli.SyncMissing", name, Plural(t.PacksMissing, "Unit.File"), ByteText(t.BytesMissing), Plural(t.MessagesMissing, "Unit.Mail")));
                    foreach (var p in t.Planned) output.WriteLine("  " + p);
                }
                else
                {
                    output.WriteLine(Loc.Format("Cli.SyncCopied", name, t.PacksCopied, Plural(t.PacksMissing, "Unit.File"), ByteText(t.BytesCopied), Plural(t.MessagesCopied, "Unit.Mail")) +
                                     (t.Cancelled ? ", " + Loc.Get("Cli.CancelledWord") : ""));
                }
            }
        }

        /// <summary>One line per second (the app reads the output of a redirected agent; a terminal gets the same lines).</summary>
        private sealed class SyncConsoleProgress(TextWriter output) : IProgress<SyncProgress>
        {
            private DateTime _last = DateTime.MinValue;

            public void Report(SyncProgress p)
            {
                var now = DateTime.UtcNow;
                if (now - _last < TimeSpan.FromSeconds(1)) return;
                _last = now;
                var percent = p.BytesTotal > 0 ? p.BytesDone * 100.0 / p.BytesTotal : 0;
                var imap = p.CurrentPack is { } c && !c.StartsWith("pack-", StringComparison.Ordinal) && c.Contains('/');
                output.WriteLine(Loc.Format(imap ? "Cli.ProgressMails" : "Cli.ProgressFiles", p.TargetName, p.PacksDone, p.PacksTotal, ByteText(p.BytesDone), ByteText(p.BytesTotal), percent.ToString("0", Loc.Culture)));
            }
        }

    }
}
