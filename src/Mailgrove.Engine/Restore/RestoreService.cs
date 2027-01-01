using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

public enum StorageCheckState
{
    /// <summary>The archive that is restored from.</summary>
    Source,
    /// <summary>Reachable and holds the same archive (set) or is empty/new.</summary>
    Ok,
    /// <summary>Folder does not exist yet; it is created and filled by the next run or "refill".</summary>
    WillBeCreated,
    NotReachable,
    /// <summary>Holds another archive: it is left alone.</summary>
    ForeignArchive,
    /// <summary>IMAP storage location: the password is needed again.</summary>
    NeedsPassword,
}

public sealed record StorageCheck(StorageTarget Target, StorageCheckState State, string? Message);

public sealed record PlannedAccount(AccountSettings Account, bool FromBackup, bool NeedsServerData, bool NeedsPassword);

/// <summary>What a restore would write (the dry run prints this).</summary>
public sealed record RestorePlan(
    AppSettings Settings, bool FromBackup, IReadOnlyList<PlannedAccount> Accounts, IReadOnlyList<StorageCheck> Storages,
    IReadOnlyList<string> PasswordsNeeded);

public enum RestoreOutcome
{
    Restored,
    /// <summary>The restore went through, but the index rebuild reported problems (single emails not readable).</summary>
    RestoredWithProblems,
    DryRun,
    /// <summary>The folder is not a restorable archive, or the local setup would be replaced without consent. Nothing was written.</summary>
    Refused,
    Failed,
    Cancelled,
}

public sealed record RestoreResult(
    RestoreOutcome Outcome, string Message, ArchiveInspection? Inspection, RestorePlan? Plan,
    long IndexedMessages = 0, long Located = 0, long Tombstoned = 0, IReadOnlyList<string>? Errors = null, bool DeletePaused = false)
{
    public bool Ok => Outcome is RestoreOutcome.Restored or RestoreOutcome.DryRun or RestoreOutcome.RestoredWithProblems;
    public IReadOnlyList<string> ProblemList => Errors ?? [];
}

public sealed record RestoreCredential(string Target, string User, string Password);

public sealed record RestoreOptions
{
    public bool DryRun { get; init; }
    /// <summary>The PC already has accounts: the restore replaces that setup (the old settings.json stays as settings.json.bak). Without this it is refused.</summary>
    public bool ReplaceExisting { get; init; }
    /// <summary>Passwords typed in during the restore (UI). The configuration backup never holds any.</summary>
    public IReadOnlyList<RestoreCredential> Credentials { get; init; } = [];
}

public sealed record RestoreProgress(string Phase, long Processed, long? Total);

/// <summary>Everything the restore needs from the outside, so that Engine stays free of the real store, index and credential store (see Composition.RestoreEnvironment).</summary>
public interface IRestoreEnvironment
{
    string LocalDataDir { get; }
    AppSettings CurrentSettings { get; }
    TimeProvider Clock { get; }
    ILog Log { get; }
    /// <summary>The archive on exactly these settings' targets (used with the picked folder only).</summary>
    IArchiveStore CreateStore(AppSettings settings);
    ISearchIndex CreateIndex(AppSettings settings);
    IMessageParser CreateParser();
    /// <summary>Is there a password for this Credential Manager target?</summary>
    bool HasCredential(string target);
    void WriteCredential(string target, string user, string password);
    /// <summary>Looks at a storage location without writing to it.</summary>
    StorageCheck Probe(StorageTarget target, ArchiveInspection source);
    /// <summary>Saves settings.json the way the caller does (the app also applies the schedule; the agent just writes the file).</summary>
    Task SaveSettingsAsync(AppSettings settings, CancellationToken ct);
}

/// <summary>
/// Restore after losing the PC (RC1). One code path for the wizard and for <c>restore &lt;path&gt; [--dry-run]</c>:
/// inspect the folder, plan the settings, pause deleting, save the settings, rebuild the index from the journal with progress, remember
/// the message fingerprints for the secondary dedup. A foreign or broken folder is refused before anything is written.
/// </summary>
public sealed class RestoreService(IRestoreEnvironment env)
{
    public Task<ArchiveInspection> InspectAsync(string path, IProgress<long>? progress = null, CancellationToken ct = default) =>
        ArchiveInspector.InspectAsync(path, progress, ct);

    /// <summary>Settings and checks the restore of <paramref name="inspection"/> would produce. Writes nothing.</summary>
    public RestorePlan Plan(ArchiveInspection inspection)
    {
        var backup = inspection.BackupSettings;
        var picked = PickedTarget(inspection, backup);

        // Backup storages stay as they were (a local folder of the old PC is created and filled again by the next run). The picked
        // location is always one of them, always enabled and always required: it is the one copy that is known to exist.
        var storages = new List<StorageTarget>();
        foreach (var t in backup?.ActiveStorages() ?? []) storages.Add(SamePath(t.Path, picked.Path) ? picked : t);
        foreach (var t in (backup?.Storages ?? []).Where(t => !t.Enabled && !SamePath(t.Path, picked.Path))) storages.Add(t);
        if (!storages.Any(t => t.Id == picked.Id)) storages.Insert(0, picked);

        var accounts = new List<PlannedAccount>();
        var settingsAccounts = new List<AccountSettings>();
        foreach (var info in inspection.Accounts)
        {
            var fromBackup = backup?.Accounts.FirstOrDefault(a => a.Id == info.Id);
            var account = fromBackup ?? AccountFromArchive(info);
            var serverData = account.Kind switch
            {
                SourceKind.Imap => string.IsNullOrWhiteSpace(account.ImapHost),
                SourceKind.OutlookStore => string.IsNullOrWhiteSpace(account.OutlookStoreFilePath) && string.IsNullOrWhiteSpace(account.OutlookStoreId),
                _ => string.IsNullOrWhiteSpace(account.PstFilePath),
            };
            // Without a backup the server data is unknown: the account stays off until the user completed it.
            if (serverData && fromBackup is null) account = account with { Enabled = false };
            var needsPassword = account.Kind == SourceKind.Imap && !string.IsNullOrWhiteSpace(account.CredentialTarget) && !env.HasCredential(account.CredentialTarget!);
            if (account.Kind == SourceKind.Imap && string.IsNullOrWhiteSpace(account.CredentialTarget)) needsPassword = true;
            accounts.Add(new PlannedAccount(account, fromBackup is not null, serverData, needsPassword));
            settingsAccounts.Add(account);
        }

        var settings = (backup ?? new AppSettings()) with
        {
            Storages = storages,
            SharePath = "",
            Accounts = settingsAccounts,
            LocalDataDir = env.LocalDataDir,   // the old PC's folder means nothing here
            OnboardingSkipped = true,
        };

        var checks = new List<StorageCheck>();
        foreach (var t in storages.Where(t => t.Enabled))
            checks.Add(SamePath(t.Path, picked.Path) && t.IsPackTarget ? new StorageCheck(t, StorageCheckState.Source, null) : env.Probe(t, inspection));

        var passwords = accounts.Where(a => a.NeedsPassword).Select(a => a.Account.DisplayName)
            .Concat(checks.Where(c => c.State == StorageCheckState.NeedsPassword).Select(c => c.Target.DisplayName)).ToList();
        return new RestorePlan(settings, backup is not null, accounts, checks, passwords);
    }

    private StorageTarget PickedTarget(ArchiveInspection inspection, AppSettings? backup)
    {
        var existing = backup?.Storages.FirstOrDefault(t => t.IsPackTarget && SamePath(t.Path, inspection.Path));
        if (existing is not null) return existing with { Enabled = true, Required = true };
        var unc = inspection.Path.TrimStart().StartsWith(@"\\", StringComparison.Ordinal);
        var used = (backup?.Storages ?? []).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var id = unc ? "share" : StorageTarget.DefaultLocalId;
        for (var i = 2; used.Contains(id); i++) id = (unc ? "share" : StorageTarget.DefaultLocalId) + "-" + i;
        return new StorageTarget
        {
            Id = id,
            DisplayName = unc ? Loc.Get("Restore.Target.Share") : Loc.Get("Restore.Target.Local"),
            Kind = unc ? StorageKind.SmbShare : StorageKind.LocalFolder,
            Path = inspection.Path,
        };
    }

    /// <summary>An account that is only known from the journal: id, name (the id), kind and what the archive holds. The server data is missing.</summary>
    private static AccountSettings AccountFromArchive(ArchiveAccountInfo info) => new()
    {
        Id = info.Id,
        DisplayName = info.DisplayName,
        Kind = info.Kind,
        CredentialTarget = info.Kind == SourceKind.Imap ? "Mailgrove/" + info.Id : null,
        Enabled = true,
    };

    private static bool SamePath(string a, string b) =>
        string.Equals(a.Trim().TrimEnd('\\', '/'), b.Trim().TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    public async Task<RestoreResult> RestoreAsync(string path, RestoreOptions? options = null, IProgress<RestoreProgress>? progress = null,
        CancellationToken ct = default)
    {
        options ??= new RestoreOptions();
        var inspection = await InspectAsync(path, progress is null ? null : new InlineProgress<long>(n => progress.Report(new RestoreProgress("Inspect", n, null))), ct);
        if (!inspection.CanRestore)
            return new RestoreResult(RestoreOutcome.Refused, inspection.Message ?? Loc.Get("Restore.Inspect.Empty"), inspection, null);

        var current = env.CurrentSettings;
        if (current.Accounts.Count > 0 && !options.ReplaceExisting)
            return new RestoreResult(RestoreOutcome.Refused, Loc.Get("Restore.NeedsReplace"), inspection, null);

        var plan = Plan(inspection);
        if (options.DryRun)
            return new RestoreResult(RestoreOutcome.DryRun, Loc.Get("Restore.DryRunDone"), inspection, plan, inspection.MessageCount, DeletePaused: true);

        var log = env.Log;
        try
        {
            // 1. Deleting stays off until the user confirms. The marker comes first: whatever happens next, nothing is deleted.
            Directory.CreateDirectory(env.LocalDataDir);
            DeletePause.Set(env.LocalDataDir, env.Clock.GetUtcNow(), inspection.ArchiveId);

            // 2. A setup that is replaced starts clean: cursors, source maps and fingerprints belong to the old setup.
            if (current.Accounts.Count > 0) ResetLocalState(env.LocalDataDir);

            // 3. Passwords typed in during the restore (never part of the backup).
            foreach (var c in options.Credentials.Where(c => c.Password.Length > 0 && c.User.Length > 0))
                env.WriteCredential(c.Target, c.User, c.Password);

            // 4. Settings first: when the index rebuild is interrupted, the setup is complete and "rebuild-index" finishes the job.
            await env.SaveSettingsAsync(plan.Settings, ct);
            log.Info($"Restore: settings written from {(plan.FromBackup ? "the configuration backup" : "the journal")}, {plan.Settings.Accounts.Count} account(s), delete paused.");

            // 5. The search index from the journal, with progress; the fingerprints for the secondary dedup are collected on the way.
            var archiveOnly = plan.Settings with { Storages = [plan.Storages.First(s => s.State == StorageCheckState.Source).Target] };
            await using var rawStore = env.CreateStore(archiveOnly);
            using var index = env.CreateIndex(archiveOnly);
            using var dedup = new SecondaryDedup(env.LocalDataDir);
            var hidden = new HashSet<string>(StringComparer.Ordinal);   // duplicates that a deduplication hid
            var store = new JournalTapStore(rawStore, (ev, size) =>
            {
                if (ev.Envelope is { } e) { dedup.Record(e, size ?? e.Size ?? 0, ev.Sha256); if (hidden.Remove(ev.Sha256)) dedup.SetHidden([(ev.Sha256, null)]); }
                else if (DuplicateMark.Parse(ev.Reason) is { } mark && hidden.Add(ev.Sha256)) dedup.SetHidden([(ev.Sha256, mark.Sha256)]);
            });
            var total = inspection.JournalEvents;
            var rebuilt = await new IndexRebuilder(store, index, env.CreateParser(), log: log)
                .RebuildAsync(progress is null ? null : new InlineProgress<RunProgress>(p => progress.Report(new RestoreProgress("RebuildIndex", p.Processed, total))), ct);
            dedup.Commit();
            ArchiveChangeNotice.Clear(env.LocalDataDir);

            var errors = rebuilt.Errors.Take(100).ToList();
            var outcome = errors.Count == 0 ? RestoreOutcome.Restored : RestoreOutcome.RestoredWithProblems;
            log.Info($"Restore finished: {rebuilt.Added} indexed, {rebuilt.Located} further locations, {rebuilt.Errors.Count} problem(s).");
            // GoBD mode: the restore goes into the audit log of the location it read (best effort, never fails the restore).
            var sourcePath = archiveOnly.Storages[0].Path;
            if (plan.Settings.GobdMode.Enabled || File.Exists(Gobd.AuditLog.PathIn(sourcePath)))
                Gobd.AuditLog.TryAppend(sourcePath, Gobd.AuditEvents.Restore, new { indexed = rebuilt.Added, problems = rebuilt.Errors.Count });
            return new RestoreResult(outcome, Loc.Get(errors.Count == 0 ? "Restore.Done" : "Restore.DoneWithProblems"), inspection, plan,
                rebuilt.Added, rebuilt.Located, rebuilt.Tombstoned, errors, DeletePaused: true);
        }
        catch (OperationCanceledException)
        {
            return new RestoreResult(RestoreOutcome.Cancelled, Loc.Get("Restore.Cancelled"), inspection, plan, DeletePaused: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Error("Restore failed", ex);
            return new RestoreResult(RestoreOutcome.Failed, Loc.Format("Restore.Failed", ex.Message), inspection, plan, DeletePaused: true);
        }
    }

    /// <summary>Forgets what the old setup knew about its sources (the archive itself and the logs stay).</summary>
    public static void ResetLocalState(string localDataDir)
    {
        foreach (var dir in new[] { "cursors", "sourcemap" })
            try { Directory.Delete(Path.Combine(localDataDir, dir), recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        SecondaryDedup.Delete(localDataDir);
    }
}

/// <summary>Passes everything through to the real store and shows every journal event to a callback (one pass over the journal serves two jobs).</summary>
internal sealed class JournalTapStore(IArchiveStore inner, Action<JournalEvent, long?> onEvent) : IArchiveStore
{
    public Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct) => inner.PutAsync(envelope, rawContent, ct);
    public Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public Task<bool> IsDurableAsync(string sha256, CancellationToken ct) => inner.IsDurableAsync(sha256, ct);
    public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct) => inner.VerifyDurableOnShareAsync(sha256, ct);
    public Task<string?> GetArchiveIdAsync(CancellationToken ct) => inner.GetArchiveIdAsync(ct);
    public Task<Stream> OpenAsync(string sha256, CancellationToken ct) => inner.OpenAsync(sha256, ct);
    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct) => inner.LocateAsync(sha256, envelope, marks, ct);
    public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct) => inner.MissingAsync(sha256, ct);
    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct) => inner.TombstoneAsync(sha256, reason, ct);
    public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => inner.VerifyAsync(deep, ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public async IAsyncEnumerable<JournalEvent> ReadJournalAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in inner.ReadJournalAsync(ct).WithCancellation(ct))
        {
            onEvent(ev, null);
            yield return ev;
        }
    }
}
