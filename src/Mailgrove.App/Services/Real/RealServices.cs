using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;

namespace Mailgrove.App.Services.Real;

/// <summary>
/// Storage status and test for the app. SMB connections that were needed for a check stay open while the app runs and are
/// dropped on dispose (only those this instance connected, an existing Windows connection is never touched).
/// </summary>
public sealed class RealStorageService(ICredentialStore credentials) : IStorageService, IDisposable
{
    private readonly StorageConnections _connections = new(credentials);

    public Task<IReadOnlyList<StorageStatus>> GetStatusAsync(AppSettings settings, CancellationToken ct) =>
        StorageProbe.CheckAsync(settings, _connections, ct: ct);

    public Task<StorageTestReport> TestAsync(StorageTarget target, int megabytes, IProgress<StorageTestProgress>? progress, CancellationToken ct) =>
        StorageTester.RunAsync(target, credentials, new StorageTestOptions { ThroughputMegabytes = megabytes }, progress, ct);

    public Task<StorageAnalysis?> AnalyzeAsync(StorageTarget candidate, AppSettings settings, StorageTestReport? test, CancellationToken ct) =>
        Task.Run<StorageAnalysis?>(async () => await StorageAnalyzer.AnalyzeAsync(candidate, settings, credentials, test,
            // Only when the test gave no rate: a short probe (the same test with a small file).
            async (t, c) => await StorageTester.RunAsync(t, credentials, new StorageTestOptions { ThroughputMegabytes = 16 }, null, c),
            null, ct), ct);

    public Task<IReadOnlyList<StorageCopyInfo>> GetCopyInfoAsync(AppSettings settings, CancellationToken ct) =>
        StorageCopyStatus.GetAsync(settings, _connections, null, ct);

    public void Dispose() => _connections.Dispose();
}

public sealed class RealOutlookStoreCatalog : IOutlookStoreCatalog
{
    /// <summary>Empty list without classic Outlook (the new Outlook has no COM interface).</summary>
    public Task<IReadOnlyList<OutlookStoreInfo>> ListStoresAsync(CancellationToken ct) => Task.Run<IReadOnlyList<OutlookStoreInfo>>(() =>
        ClassicOutlook.IsInstalled
            ? ClassicOutlook.ListStores().Select(s => new OutlookStoreInfo(s.DisplayName, s.FilePath ?? "", s.StoreId, s.Type, s.Account?.EmailAddress)).ToList()
            : [], ct);
}

/// <summary>
/// Maintenance. "Rebuild index" runs in the agent (the agent is the only index writer); verify reads the archive in
/// process; the deletion estimate counts archived mails in the local index.
/// </summary>
public sealed class RealMaintenanceService(ISettingsService settings, ISearchIndex index) : IMaintenanceService
{
    public async Task RebuildIndexAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var agent = AgentProcess.Locate() ?? throw new FileNotFoundException(L10n.Get("Real.AgentMissing"));
        var s = settings.Current;
        var (code, output) = await AgentProcess.RunAsync(agent, ["rebuild-index"], s.LocalDataDir,
            line =>
            {
                // "RebuildIndex: 1234" -> progress text in the current language
                const string prefix = "RebuildIndex: ";
                if (line.StartsWith(prefix, StringComparison.Ordinal) && long.TryParse(line[prefix.Length..], out var n))
                    progress?.Report(L10n.Format("Real.IndexProgress", n.ToString("N0", Mailgrove.Localization.Loc.Culture)));
            }, ct);
        if (code != 0)
            throw new InvalidOperationException(LastLines(output) is { Length: > 0 } t ? t : L10n.Format("Real.AgentExit", code));
    }

    /// <summary>As in the command line: a check does not run while a deduplication changes the archive. The caller shows the message.</summary>
    private static IDisposable LockForVerify() =>
        Mailgrove.Engine.ArchiveLocks.TryForVerify() ?? throw new InvalidOperationException(Mailgrove.Localization.Loc.Get("Verify.DedupRunning"));

    public async Task<VerifyReport> VerifyArchiveAsync(bool deep, CancellationToken ct)
    {
        var s = settings.Current;
        if (s.ActiveStorages().Count == 0)
            throw new InvalidOperationException(Mailgrove.Localization.Loc.Get("Store.NoneConfigured"));
        using var gate = LockForVerify();
        await using var store = RealBackend.CreateStore(s);
        return await store.VerifyAsync(deep, ct);
    }

    public async Task<Mailgrove.Store.ReplicaVerifyReport?> VerifyPerTargetAsync(bool deep, CancellationToken ct)
    {
        var s = settings.Current;
        if (s.ActiveStorages().Count == 0)
            throw new InvalidOperationException(Mailgrove.Localization.Loc.Get("Store.NoneConfigured"));
        using var gate = LockForVerify();
        await using var store = RealBackend.CreateStore(s);
        return store is Mailgrove.Store.IReplicaStore replica ? await replica.VerifyPerTargetAsync(deep, ct) : null;
    }

    public async Task<long> EstimateDeletionAsync(string accountId, int olderThanDays, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-olderThanDays);
        var r = await index.SearchAsync(new SearchQuery { AccountId = accountId, To = cutoff, Take = 0 }, ct);
        return r.TotalCount;
    }

    private static string LastLines(string output) =>
        string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3));
}
