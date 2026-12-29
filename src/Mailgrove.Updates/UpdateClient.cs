using Velopack;
using Velopack.Sources;
using Mailgrove.Engine;

namespace Mailgrove.Updates;

/// <summary>The part of Velopack the app and the CLI use. A seam so tests and the demo never reach for the network.</summary>
public interface IUpdateClient
{
    /// <summary>False when the app does not run from a Velopack install (development build, portable zip): there is nothing to update.</summary>
    bool IsInstalled { get; }
    /// <summary>The unpacked portable zip: it can update itself, but it is not the installation that owns the scheduled task.</summary>
    bool IsPortable => false;
    string CurrentVersion { get; }
    Task<UpdateOffer?> CheckAsync(CancellationToken ct);
    Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct);
    /// <summary>Version of an update that is downloaded and waits for the next restart, or null.</summary>
    string? PendingVersion { get; }
    /// <summary>Starts the update after this process exits. <paramref name="restart"/>: start the app again afterwards.</summary>
    void ApplyAfterExit(UpdateOffer offer, bool restart);
    /// <summary>Installs the update that waits for a restart and starts the new version. The process ends.</summary>
    void ApplyPendingNowAndRestart();
}

public sealed class VelopackUpdateClient : IUpdateClient
{
    public const string RepositoryUrl = "https://github.com/hugsystems/mailgrove";

    private readonly UpdateManager _manager;
    private readonly RecordingSource _source;

    public VelopackUpdateClient(string repositoryUrl = RepositoryUrl) : this(new GithubSource(repositoryUrl, null, false)) { }

    public VelopackUpdateClient(IUpdateSource source)
    {
        _source = new RecordingSource(source);
        _manager = new UpdateManager(_source);
    }

    public bool IsInstalled => _manager.IsInstalled;
    public bool IsPortable => _manager.IsPortable;
    public string CurrentVersion => _manager.CurrentVersion?.ToString() ?? "0.0.0";
    public string? PendingVersion => _manager.UpdatePendingRestart?.Version.ToString();

    public async Task<UpdateOffer?> CheckAsync(CancellationToken ct)
    {
        var info = await _manager.CheckForUpdatesAsync();
        if (info is null) return null;
        var target = info.TargetFullRelease;
        var current = CurrentVersion;
        // Notes of every version between the installed one and the new one, newest first. The feed the check just read has them all.
        var notes = (_source.LastFeed?.Assets ?? [])
            .Where(a => a.Type == VelopackAssetType.Full
                        && UpdatePolicy.CompareVersions(a.Version.ToString(), current) > 0
                        && UpdatePolicy.CompareVersions(a.Version.ToString(), target.Version.ToString()) <= 0)
            .OrderByDescending(a => a.Version.ToString(), Comparer<string>.Create(UpdatePolicy.CompareVersions))
            .Select(a => new ReleaseNote(a.Version.ToString(), a.NotesMarkdown ?? ""))
            .ToList();
        if (notes.Count == 0) notes.Add(new ReleaseNote(target.Version.ToString(), target.NotesMarkdown ?? ""));
        return new UpdateOffer(current, target.Version.ToString(), notes, notes.Any(n => ReleaseNotes.IsCritical(n.Markdown)), info);
    }

    public Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct) =>
        _manager.DownloadUpdatesAsync((UpdateInfo)offer.Handle, progress, ct);

    public void ApplyAfterExit(UpdateOffer offer, bool restart) =>
        _manager.WaitExitThenApplyUpdates(((UpdateInfo)offer.Handle).TargetFullRelease, silent: true, restart: restart);

    public void ApplyPendingNowAndRestart()
    {
        if (_manager.UpdatePendingRestart is { } pending) _manager.ApplyUpdatesAndRestart(pending);
    }

    /// <summary>Passes everything through and keeps the last feed, so the notes of the versions in between need no second request.</summary>
    private sealed class RecordingSource(IUpdateSource inner) : IUpdateSource
    {
        public VelopackAssetFeed? LastFeed { get; private set; }

        public async Task<VelopackAssetFeed> GetReleaseFeed(Velopack.Logging.IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
            => LastFeed = await inner.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);

        public Task DownloadReleaseEntry(Velopack.Logging.IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress, CancellationToken cancelToken = default)
            => inner.DownloadReleaseEntry(logger, releaseEntry, localFile, progress, cancelToken);
    }
}

/// <summary>Why the app may not install now.</summary>
public static class RunGuard
{
    /// <summary>True while an archive run holds the run lock (scheduled or started by hand). Updating then would cut it off.</summary>
    public static bool IsRunActive()
    {
        using var gate = SingleInstance.TryAcquire();
        return gate is null;
    }
}
