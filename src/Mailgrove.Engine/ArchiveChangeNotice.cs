using System.Text.Json;

namespace Mailgrove.Engine;

/// <summary>
/// "The archive was replaced or restored" (archive-changed.json in the local data folder). The search index is kept then, because the old archive may
/// come back, so it can show emails that the archive of today does not hold. As long as this notice is there, search and status say so. Rebuilding
/// the index (which reads the archive that is there) ends it.
/// </summary>
public sealed record ArchiveChangeNotice(DateTimeOffset NoticedAt)
{
    private static string PathFor(string localDataDir) => Path.Combine(localDataDir, "archive-changed.json");

    public static ArchiveChangeNotice? Read(string localDataDir)
    {
        var path = PathFor(localDataDir);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ArchiveChangeNotice>(File.ReadAllText(path), SettingsService.JsonOptions); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new ArchiveChangeNotice(File.GetLastWriteTimeUtc(path)); }
    }

    /// <summary>The text for the user, or null when there is nothing to say.</summary>
    public static string? Text(string localDataDir) =>
        Read(localDataDir) is { } n ? Localization.Loc.Format("Search.ArchiveChanged", n.NoticedAt.ToLocalTime().ToString("d", Localization.Loc.Culture)) : null;

    public static void Write(string localDataDir, DateTimeOffset now, ILog log)
    {
        try { AtomicFile.WriteAllText(PathFor(localDataDir), JsonSerializer.Serialize(new ArchiveChangeNotice(now), SettingsService.JsonOptions)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Warn($"Notice about the changed archive not written: {ex.Message}"); }
    }

    public static void Clear(string localDataDir) => AtomicFile.TryDelete(PathFor(localDataDir));
}
