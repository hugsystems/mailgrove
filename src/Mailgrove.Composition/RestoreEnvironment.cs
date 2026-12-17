using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>The real store, index, parser and credential store behind <see cref="RestoreService"/> (shared by the app and the agent).</summary>
public sealed class RestoreEnvironment(string localDataDir, AppSettings current, Func<AppSettings, CancellationToken, Task> saveSettings,
    ICredentialStore credentials, ILog log, TimeProvider clock) : IRestoreEnvironment
{
    public string LocalDataDir => localDataDir;
    public AppSettings CurrentSettings => current;
    public TimeProvider Clock => clock;
    public ILog Log => log;

    public IArchiveStore CreateStore(AppSettings settings) =>
        RealBackend.CreateStore(settings with { LocalDataDir = localDataDir }, credentials, message => log.Warn(message));

    public ISearchIndex CreateIndex(AppSettings settings) => RealBackend.CreateIndex(settings with { LocalDataDir = localDataDir });

    public IMessageParser CreateParser() => RealBackend.CreateParser();

    public bool HasCredential(string target)
    {
        try { return credentials.Read(target) is not null; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    public void WriteCredential(string target, string user, string password) => credentials.Write(target, user, password);

    public Task SaveSettingsAsync(AppSettings settings, CancellationToken ct) => saveSettings(settings, ct);

    public StorageCheck Probe(StorageTarget target, ArchiveInspection source)
    {
        if (target.IsImap)
            return !string.IsNullOrWhiteSpace(target.CredentialTarget) && HasCredential(target.CredentialTarget!)
                ? new StorageCheck(target, StorageCheckState.Ok, null)
                : new StorageCheck(target, StorageCheckState.NeedsPassword, Loc.Get("Restore.Storage.ImapNeedsPassword"));

        // A share with stored credentials is connected first (no drive letter); the connection is dropped again afterwards.
        if (!string.IsNullOrWhiteSpace(target.CredentialTarget))
        {
            using var connections = new StorageConnections(credentials);
            var prepared = connections.PrepareOne(target, createFolder: false);
            if (!prepared.Ready) return new StorageCheck(target, StorageCheckState.NotReachable, prepared.Message);
            return Inspect(target, source);
        }
        return Inspect(target, source);
    }

    private static StorageCheck Inspect(StorageTarget target, ArchiveInspection source)
    {
        var folder = TargetFolderProbe.Inspect(target.Path.Trim());
        return folder.Kind switch
        {
            TargetFolderKind.Missing => new StorageCheck(target, StorageCheckState.WillBeCreated, Loc.Get("Restore.Storage.WillBeCreated")),
            TargetFolderKind.Empty => new StorageCheck(target, StorageCheckState.Ok, null),
            TargetFolderKind.Archive when string.Equals(folder.SetId, source.ArchiveSetId, StringComparison.Ordinal) =>
                new StorageCheck(target, StorageCheckState.Ok, null),
            TargetFolderKind.Archive => new StorageCheck(target, StorageCheckState.ForeignArchive, Loc.Get("Analysis.Foreign")),
            TargetFolderKind.ForeignFiles => new StorageCheck(target, StorageCheckState.ForeignArchive, folder.Message),
            _ => new StorageCheck(target, StorageCheckState.NotReachable, folder.Message),
        };
    }
}

/// <summary>Creates the <see cref="RestoreService"/> with the real parts. The agent command <c>restore</c> and the app wizard both use this.</summary>
public static class RestoreServiceFactory
{
    /// <param name="current">The settings that are in use now (an empty setup on a new PC).</param>
    /// <param name="saveSettings">How the caller saves settings.json (the app also applies the schedule, the agent just writes the file).</param>
    public static RestoreService Create(AppSettings current, Func<AppSettings, CancellationToken, Task> saveSettings,
        ICredentialStore? credentials = null, ILog? log = null, TimeProvider? clock = null) =>
        new(new RestoreEnvironment(current.LocalDataDir, current, saveSettings, credentials ?? RealBackend.CreateCredentialStore(),
            log ?? NullLog.Instance, clock ?? TimeProvider.System));

    /// <summary>The agent's way: settings.json at <paramref name="settingsPath"/> (null = the default one), no scheduler.</summary>
    public static RestoreService CreateForFile(AppSettings current, string? settingsPath, ICredentialStore? credentials = null, ILog? log = null) =>
        Create(current, (s, ct) => new SettingsService(settingsPath).SaveAsync(s, ct), credentials, log);
}
