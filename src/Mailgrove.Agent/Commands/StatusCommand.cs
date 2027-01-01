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
        // ---------------------------------------------------------------- status

        /// <summary>"status": state of the last run, the last runs, and (without opening any pack) what each target holds and lacks.</summary>
        public static async Task<int> StatusCommand(AppSettings settings, IReplicaStore? view, TextWriter output, CancellationToken ct, bool taskMissing = false)
        {
            var status = new RunStatusStore(settings.LocalDataDir).Read();
            if (status is null)
            {
                output.WriteLine(Loc.Get("Cli.NoRun"));
            }
            else
            {
                output.WriteLine(Loc.Format("Cli.State", status.State));
                if (status.State == RunState.Running)
                    output.WriteLine("  " + RunningText(status));
                output.WriteLine("  " + Loc.Format("Cli.LastSuccess", Fmt(status.LastSuccessAt)));
                output.WriteLine("  " + Loc.Format("Cli.NextRun", Fmt(taskMissing ? null : status.NextRunAt)));   // it is computed from the settings: without the task nothing starts then
                output.WriteLine("  " + Loc.Format("Cli.Reachable", status.ShareReachable is { } b ? (b ? Loc.Get("Cli.Yes") : Loc.Get("Cli.No")) : Loc.Get("Cli.Unknown")));
                foreach (var e in status.Errors.OrderBy(RunNotice.IsNotice).Take(5)) output.WriteLine("  " + EntryLine(e));   // errors first
            }

            long? unique = null;
            if (view is not null)
            {
                try
                {
                    var states = await view.GetCopyStatesAsync(ct);
                    unique = states.Where(s => !s.ForeignArchive).Select(s => s.TotalMessages).DefaultIfEmpty(0).Max();
                    output.WriteLine(Loc.Format("Cli.Storage", string.Join(" · ", states.Select(StateEntry)
                        .Append(Loc.Format("Cli.Unique", Plural((int)unique.Value, "Unit.Mail"))))));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    output.WriteLine(Loc.Format("Cli.StorageUnknown", ex.Message));
                }
            }

            // Per account: what the archive holds, what was read from the mailbox, and how many of those are duplicates.
            var counted = AccountCounts(settings);
            foreach (var (account, c) in counted)
                output.WriteLine(Loc.Format("Cli.AccountCount", account.DisplayName, CountTexts.Archive(c.Archived, c.InMailbox, c.Duplicates)));
            if (counted.Count > 1)
            {
                var total = TotalCounts(counted, unique);
                output.WriteLine(Loc.Format("Cli.ArchiveCount", CountTexts.Archive(total.Archived, total.InMailbox, total.Duplicates)));
            }

            // W4 P3: last archive check, its result and when the next one is due.
            foreach (var line in VerificationStatus.Lines(settings, DateTimeOffset.UtcNow)) output.WriteLine(line);

            var history = await new RunHistory(settings.LocalDataDir).ReadLastAsync(5, ct);
            if (history.Count > 0) output.WriteLine(Loc.Get("Cli.LastRuns"));
            foreach (var h in history)
            {
                output.WriteLine($"  {Fmt(h.Started)}  {h.State}  {Commands.RunsListCommand.RunText(h)}");
            }
            return 0;
        }

        /// <summary>A deduplication works on the whole archive and counts bytes (journal entries while it reads, without a total): then only the share says something.</summary>
        internal static string RunningText(RunStatus status)
        {
            if (status.Phase is not ("dedup" or "dedup-undo")) return Loc.Format("Cli.Running", status.CurrentAccountId, status.Phase, status.Processed);
            var text = status.Phase == "dedup-undo" ? Loc.Get("Cli.RunningDedupUndo") : status.CurrentItem == "apply" ? Loc.Get("Cli.RunningDedupApply") : Loc.Get("Cli.RunningDedupFind");
            return status.Total is > 0 and var total ? $"{text}: {Math.Min(100, status.Processed * 100.0 / total).ToString("0", Loc.Culture)} %" : text;
        }

        internal static string CopyStateText(TargetCopyState s) => StateEntry(s);

        /// <summary>The counts of every account that has been archived (from its source map, read-only), in the order of the settings.</summary>
        internal static IReadOnlyList<(AccountSettings Account, ArchiveCounts Counts)> AccountCounts(AppSettings settings) =>
            settings.Accounts.Select(a => (Account: a, Counts: SourceMap.ReadCounts(settings.LocalDataDir, a.Id)))
                .Where(x => x.Counts is { IsEmpty: false }).Select(x => (x.Account, x.Counts!)).ToList();

        /// <summary>
        /// Totals over the accounts. The archive count is the number of different emails in the archive when it is known (a mail that two accounts hold
        /// counts once), otherwise the sum.
        /// </summary>
        internal static ArchiveCounts TotalCounts(IReadOnlyList<(AccountSettings Account, ArchiveCounts Counts)> rows, long? uniqueInArchive) =>
            new(uniqueInArchive is > 0 ? uniqueInArchive.Value : rows.Sum(r => r.Counts.Archived), rows.Sum(r => r.Counts.InMailbox), rows.Sum(r => r.Counts.Duplicates));

        private static string StateEntry(TargetCopyState s)
        {
            var name = s.Target.DisplayName;
            if (!s.Reachable) return Loc.Format("Cli.NotReachable", name);
            if (s.Error is not null) return Loc.Format("Cli.NotReadable", name, s.Error);
            if (s.ForeignArchive) return Loc.Format("Cli.ForeignArchive", name);
            if (s.Target.IsImap)
                return s.Complete ? Loc.Format("Cli.ImapComplete", name, Plural(s.Packs, "Unit.Mail"))
                    : Loc.Format("Cli.ImapPartial", name, s.Packs, Plural(s.TotalPacks, "Unit.Mail"), Plural(s.MissingPacks, "Unit.Mail"));
            if (s.Complete) return Loc.Format("Cli.FilesComplete", name, Plural(s.Packs, "Unit.File"), Plural(s.Messages, "Unit.Mail"));
            return Loc.Format("Cli.FilesPartial", name, s.Packs, Plural(s.TotalPacks, "Unit.File"), s.Messages, Plural(s.TotalMessages, "Unit.Mail"),
                Plural(s.MissingPacks, "Unit.File"), ByteText(s.MissingBytes));
        }

    }
}

namespace Mailgrove.Agent.Commands
{
    /// <summary>State of the last run, the copy state per storage location and the last runs.</summary>
    public sealed class StatusCliCommand : Cli.CliCommand
    {
        public override string Path => "status";

        public override async Task<int> RunAsync(Cli.CliContext ctx)
        {
            if (!ctx.Json)
            {
                IReplicaStore? view = null;
                try { view = ctx.Settings.ActiveStorages().Count == 0 ? null : ctx.Root.CreateView(ctx.Settings); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { Console.Error.WriteLine(Loc.Format("Cli.StorageUnknown", ex.Message)); }
                try
                {
                    var health = await ScheduleHealthAsync(ctx);
                    var exit = await AgentProgram.StatusCommand(ctx.Settings, view, ctx.Out, ctx.Ct, health.State == ScheduleHealthState.TaskMissing);
                    ctx.Out.WriteLine(ScheduleLine(health));
                    if (ArchiveChangeNotice.Text(ctx.Settings.LocalDataDir) is { } note) ctx.Out.WriteLine(note);
                    return exit;
                }
                finally { if (view is not null) await view.DisposeAsync(); }
            }

            var task = await ScheduleHealthAsync(ctx);
            var status = new RunStatusStore(ctx.Settings.LocalDataDir).Read();
            var states = await CopyStatesAsync(ctx);
            var counted = AgentProgram.AccountCounts(ctx.Settings);
            var archive = AgentProgram.TotalCounts(counted, states.Where(s => !s.ForeignArchive).Select(s => s.TotalMessages).DefaultIfEmpty(0).Max());
            var history = await new RunHistory(ctx.Settings.LocalDataDir).ReadLastAsync(5, ctx.Ct);
            return ctx.Emit(new
            {
                run = status is null ? null : new
                {
                    state = status.State.ToString().ToLowerInvariant(), startedAt = status.StartedAt, finishedAt = status.FinishedAt, lastSuccessAt = status.LastSuccessAt,
                    nextRunAt = task.State == ScheduleHealthState.TaskMissing ? null : status.NextRunAt, shareReachable = status.ShareReachable, currentAccount = status.CurrentAccountId, phase = status.Phase,
                    processed = status.Processed, total = status.Total, added = status.Added, duplicates = status.Duplicates, deleted = status.Deleted, errors = status.Errors,
                },
                archive = new { archived = archive.Archived, inMailbox = archive.InMailbox, duplicates = archive.Duplicates },
                accounts = counted.Select(r => new { id = r.Account.Id, name = r.Account.DisplayName, archived = r.Counts.Archived, inMailbox = r.Counts.InMailbox, duplicates = r.Counts.Duplicates }).ToList(),
                storages = states.Select(CopyView).ToList(),
                lastRuns = history.Select(RunsListCommand.RunView).ToList(),
                deletePaused = DeletePause.IsActive(ctx.Settings.LocalDataDir),
                archiveChangedAt = ArchiveChangeNotice.Read(ctx.Settings.LocalDataDir)?.NoticedAt,
                schedule = new
                {
                    mode = ctx.Settings.Schedule.Mode.ToString().ToLowerInvariant(),
                    active = ctx.Settings.Schedule.IsActive,
                    task = task.State,
                    repairCommand = task.NeedsRepair ? "mailgrove schedule repair" : null,
                },
                verification = new
                {
                    enabled = ctx.Settings.Schedule.Verification.Enabled,
                    deleteBlocked = VerificationGate.DeleteBlockedReason(ctx.Settings) is not null,
                    targets = VerificationStatus.Read(ctx.Settings, DateTimeOffset.UtcNow).Select(t => new
                    {
                        id = t.TargetId, name = t.TargetName, lastCheckAt = t.LastCheckAt, lastKind = t.LastKind, lastOk = t.LastOk, problems = t.LastProblems,
                        firstProblem = t.LastProblemText, inProgress = t.InProgress, nextKind = t.NextKind, nextDueAt = t.NextAt,
                        lastMegabytesPerSecond = Math.Round(t.LastMegabytesPerSecond, 1),
                    }).ToList(),
                },
            }, _ => { });
        }

        /// <summary>The state of the Windows task. Without a settings file (before the setup) there is no schedule yet, only its default.</summary>
        private static async Task<ScheduleHealth> ScheduleHealthAsync(Cli.CliContext ctx) =>
            File.Exists(ctx.SettingsFile.FilePath)
                ? await ctx.Platform.CheckScheduleAsync(ctx.Settings.Schedule, ctx.Ct)
                : new ScheduleHealth(ScheduleHealthState.NotScheduled);

        /// <summary>The line of "status" for the Windows task: a warning with the command that fixes it when the task is missing or starts another program.</summary>
        internal static string ScheduleLine(ScheduleHealth health) => health.State switch
        {
            ScheduleHealthState.TaskMissing => Loc.Get("Cli2.TaskMissing"),
            ScheduleHealthState.WrongAgentPath => Loc.Format("Cli2.TaskWrongAgent", health.ActualAgentPath ?? ""),
            ScheduleHealthState.NotScheduled => Loc.Get("Cli2.TaskOff"),
            ScheduleHealthState.Unknown => Loc.Get("Cli2.TaskUnknown"),
            _ => Loc.Get("Cli2.TaskOk"),
        };

        /// <summary>The copy state of each active storage location (empty if none is configured or the view cannot be opened).</summary>
        internal static async Task<IReadOnlyList<TargetCopyState>> CopyStatesAsync(Cli.CliContext ctx)
        {
            if (ctx.Settings.ActiveStorages().Count == 0) return [];
            IReplicaStore? view = null;
            try
            {
                view = ctx.Root.CreateView(ctx.Settings);
                return view is null ? [] : await view.GetCopyStatesAsync(ctx.Ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                ctx.Warn(Loc.Format("Cli.StorageUnknown", ex.Message));
                return [];
            }
            finally { if (view is not null) await view.DisposeAsync(); }
        }

        internal static object CopyView(TargetCopyState s) => new
        {
            id = s.Target.Id, name = s.Target.DisplayName, reachable = s.Reachable, error = s.Error,
            imap = s.Target.Imap is not null, foreignArchive = s.ForeignArchive, complete = s.Complete, packs = s.Packs, totalPacks = s.TotalPacks, messages = s.Messages,
            totalMessages = s.TotalMessages, missingPacks = s.MissingPacks, missingBytes = s.MissingBytes,
        };
    }
}
