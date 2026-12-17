using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>Copy state of one target plus the space at its location (settings page: "belegt / frei").</summary>
public sealed record StorageCopyInfo(TargetCopyState State, DiskSpaceInfo? Space);

/// <summary>
/// The quick comparison behind "124 von 124 Mails · 2 von 2 Packs": reads journals and pack lists of the enabled targets
/// (incrementally, from a cache of its own), never opens a pack and never writes to a target. Not meant to be called every second.
/// </summary>
public static class StorageCopyStatus
{
    public static Task<IReadOnlyList<StorageCopyInfo>> GetAsync(AppSettings settings, StorageConnections connections,
        Func<string, DiskSpaceInfo?>? diskSpace, CancellationToken ct) =>
        Task.Run<IReadOnlyList<StorageCopyInfo>>(async () =>
        {
            var targets = StoreTargets.Order(settings.ActiveStorages());
            if (targets.Count == 0 || !targets.Any(t => t.IsPackTarget)) return [];
            foreach (var t in targets) connections.PrepareOne(t, createFolder: false);   // connect only

            var credentials = RealBackend.CreateCredentialStore();
            var stores = targets.Select(t => StoreTargets.ToStoreTarget(t, credentials)).ToList();
            await using var view = ReplicatedArchiveStore.CreateView(stores, settings.LocalDataDir, StoreTargets.AccountNames(settings));
            var states = await view.GetCopyStatesAsync(ct).ConfigureAwait(false);
            var space = diskSpace ?? DiskSpace.TryGet;
            // An IMAP server has no folder whose free space could be read.
            return states.Select(s => new StorageCopyInfo(s, s.Reachable && !s.Target.IsImap ? space(s.Target.Path) : null)).ToList();
        }, ct);
}
