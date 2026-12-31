using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Index;
using Mailgrove.Sources.Credentials;
using Mailgrove.Sources.Imap;
using Mailgrove.Sources.Outlook;
using Mailgrove.Sources.Pst;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>The real implementations behind the contracts, created from <see cref="AppSettings"/>. Shared by Agent and App.</summary>
public static class RealBackend
{
    public static string IndexPath(string localDataDir) => Path.Combine(localDataDir, "index.db");

    /// <summary>
    /// The archive on all enabled storage targets. SMB targets with stored credentials are connected first (no drive letter,
    /// dropped again on dispose if we connected them); a target that cannot be reached is simply "down" for the store.
    /// Local folders come first: they are preferred for reading.
    /// </summary>
    public static IArchiveStore CreateStore(AppSettings s, ICredentialStore? credentials = null, Action<string>? warn = null) =>
        CreateReplicatedStore(s, credentials, warn);

    /// <summary>Where warnings about single storage targets go when no explicit sink is given (the agent logs and prints them).</summary>
    public static Action<string>? WarningSink { get; set; }

    public static FlushReportingArchiveStore CreateReplicatedStore(AppSettings s, ICredentialStore? credentials = null, Action<string>? warn = null)
    {
        warn ??= WarningSink;
        var active = s.ActiveStorages();
        if (active.Count == 0)
            throw new InvalidOperationException(Loc.Get("Store.NoneConfigured"));

        // A3: an archive needs at least one pack target (local folder or SMB); IMAP targets only mirror it.
        if (!active.Any(t => t.IsPackTarget))
            throw new InvalidOperationException(Loc.Get("Store.ImapOnly"));
        credentials ??= CreateCredentialStore();
        var connections = new StorageConnections(credentials, localDataDir: s.LocalDataDir);
        try
        {
            foreach (var prep in connections.Prepare(active))
                if (!prep.Ready) warn?.Invoke(Loc.Format("Store.TargetWarning", prep.Target.DisplayName, prep.Message));

            var ordered = StoreTargets.Order(active).Select(t => StoreTargets.ToStoreTarget(t, credentials)).ToList();
            var store = new ReplicatedArchiveStore(ordered, s.LocalDataDir, s.PackTargetBytes, Environment.MachineName,
                accountNames: StoreTargets.AccountNames(s));
            // W4/P4: hash chain, read-only attribute and deletion lock; all no-ops while GoBD mode was never used. Read live from settings.json:
            // a store that stays open (the app keeps one) must see GoBD mode being turned on or off.
            store.JournalChain = new Mailgrove.Engine.Gobd.GobdJournalChain(
                Mailgrove.Engine.Gobd.GobdSettingsSource.Live(Path.Combine(s.LocalDataDir, "settings.json"), s.GobdMode));
            return new FlushReportingArchiveStore(store, connections, warn, s.LocalDataDir);
        }
        catch
        {
            connections.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Read-only view on the given targets (default: the active ones) for copy status and planning. SMB targets with stored
    /// credentials are connected first. Never writes to a target and never touches the staging of a running agent, so the app may
    /// use it at any time. Null if there are no targets.
    /// </summary>
    public static ReplicaView? CreateView(AppSettings s, IReadOnlyList<StorageTarget>? targets = null, ICredentialStore? credentials = null, int packCacheSize = 0)
    {
        var list = (targets ?? s.ActiveStorages()).Where(t => t.HasLocation).ToList();
        if (list.Count == 0) return null;
        // Without a pack target there is nothing to look at (an IMAP target alone is no archive, A3).
        if (!list.Any(t => t.IsPackTarget)) return null;
        credentials ??= CreateCredentialStore();
        var connections = new StorageConnections(credentials);
        try
        {
            foreach (var t in list.Where(t => t.Enabled)) connections.PrepareOne(t, createFolder: false);   // connect only, never create a folder
            var ordered = StoreTargets.Order(list).Select(t => StoreTargets.ToStoreTarget(t, credentials)).ToList();
            return new ReplicaView(ReplicatedArchiveStore.CreateView(ordered, s.LocalDataDir, StoreTargets.AccountNames(s), packCacheSize), connections);
        }
        catch
        {
            connections.Dispose();
            throw;
        }
    }

    /// <summary>The archive on the active targets for reading only (see <see cref="CreateView"/>). Throws like <see cref="CreateStore"/> when none is set up.</summary>
    public static IArchiveStore CreateReadOnlyStore(AppSettings s, ICredentialStore? credentials = null) =>
        CreateView(s, null, credentials, PackArchiveStore.DefaultPackCacheSize)?.Archive ?? throw new InvalidOperationException(Loc.Get(s.ActiveStorages().Count == 0 ? "Store.NoneConfigured" : "Store.ImapOnly"));

    public static ISearchIndex CreateIndex(AppSettings s) => new SqliteSearchIndex(IndexPath(s.LocalDataDir));

    public static bool ClassicOutlookInstalled() => ClassicOutlook.IsInstalled;

    public static IMessageParser CreateParser() => new MessageParser();

    public static ICredentialStore CreateCredentialStore() => new WindowsCredentialStore();

    /// <summary>Source per account kind. PST accounts follow <see cref="AppSettings.PstImport"/> (see <see cref="PlanPstSource"/>).</summary>
    public static IMailSourceFactory CreateSources(AppSettings s, ICredentialStore credentials, Func<bool>? classicOutlookAvailable = null)
    {
        var outlook = classicOutlookAvailable ?? (() => ClassicOutlook.IsInstalled);
        return new DelegateMailSourceFactory(account => account.Kind switch
        {
            SourceKind.Imap => new ImapMailSource(account, credentials),
            SourceKind.OutlookStore => new OutlookComMailSource(account),
            SourceKind.PstFile => CreatePstSource(account, PlanPstSource(s.PstImport, outlook())),
            _ => throw new NotSupportedException($"Unknown source '{account.Kind}' for account '{account.Id}'."),
        });
    }

    /// <summary>true = read the PST through classic Outlook (lossless .msg), false = rebuild .eml without Outlook.</summary>
    public static bool PlanPstSource(PstImportMode mode, bool classicOutlookAvailable) => mode switch
    {
        PstImportMode.OutlookCom => true,           // forced: fails with a clear message when Outlook is missing
        PstImportMode.Reconstruct => false,
        _ => classicOutlookAvailable,
    };

    /// <summary>
    /// Account used by "import-pst": through Outlook the PST is attached temporarily (OutlookStore, .msg); otherwise it is read
    /// directly (PstFile, .eml). The returned cursor key suffix differs per mode so switching modes never reuses a foreign cursor.
    /// </summary>
    public static (AccountSettings Account, string CursorSuffix) PlanImportAccount(AccountSettings account, string pstPath,
        PstImportMode mode, bool classicOutlookAvailable)
    {
        if (PlanPstSource(mode, classicOutlookAvailable))
            return (account with { Kind = SourceKind.OutlookStore, OutlookStoreFilePath = pstPath, OutlookStoreDisplayName = null,
                                   OutlookMountTemporarily = true, PstFilePath = pstPath }, "-outlook");
        return (account with { Kind = SourceKind.PstFile, PstFilePath = pstPath }, "");
    }

    private static IMailSource CreatePstSource(AccountSettings account, bool viaOutlook)
    {
        if (!viaOutlook) return ModeTaggedSource.Create("pst", new PstFileSource(account));
        var path = account.PstFilePath ?? throw new InvalidOperationException($"Account '{account.Id}' has no PST path.");
        var asOutlook = account with { Kind = SourceKind.OutlookStore, OutlookStoreFilePath = path, OutlookMountTemporarily = true };
        // Envelopes keep Source = OutlookStore; the PST is detached from the profile again when the source is disposed.
        return ModeTaggedSource.Create("outlook", new OutlookComMailSource(asOutlook));
    }
}
