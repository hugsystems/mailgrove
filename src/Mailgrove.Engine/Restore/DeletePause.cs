using System.Text.Json;

namespace Mailgrove.Engine;

/// <summary>Content of &lt;localData&gt;/delete-paused.json.</summary>
public sealed record DeletePauseInfo(DateTimeOffset RestoredAt, string? ArchiveId);

/// <summary>
/// "Deleting from the sources is paused after a restore" (RC1). A restored PC has lost its cursors and its source map, so the first
/// runs must never delete anything. The marker is a small local file: it works for the app, the agent and the scheduled task alike,
/// without any of them having to pass a flag around. <see cref="Clear"/> is the user's explicit "Turn it back on".
/// </summary>
public static class DeletePause
{
    public const string FileName = "delete-paused.json";

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, FileName);

    public static bool IsActive(string localDataDir) => File.Exists(PathFor(localDataDir));

    public static DeletePauseInfo? Read(string localDataDir)
    {
        try
        {
            var path = PathFor(localDataDir);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<DeletePauseInfo>(File.ReadAllText(path), SettingsService.JsonOptions)
                   ?? new DeletePauseInfo(DateTimeOffset.MinValue, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable marker still pauses deleting: the safe side.
            return new DeletePauseInfo(DateTimeOffset.MinValue, null);
        }
    }

    public static void Set(string localDataDir, DateTimeOffset restoredAt, string? archiveId) =>
        AtomicFile.WriteAllText(PathFor(localDataDir), JsonSerializer.Serialize(new DeletePauseInfo(restoredAt, archiveId), SettingsService.JsonOptions));

    /// <summary>The user confirmed: deleting after the retention works again.</summary>
    public static void Clear(string localDataDir) => AtomicFile.TryDelete(PathFor(localDataDir));

    /// <summary>
    /// Turning deleting back on is offered only after one normal run finished after the restore (lost cursors and an empty
    /// source map are rebuilt by that run).
    /// </summary>
    public static bool CanBeLifted(string localDataDir, DateTimeOffset? lastSuccessAt)
    {
        var info = Read(localDataDir);
        return info is not null && lastSuccessAt is { } ok && ok > info.RestoredAt;
    }
}
