using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>Persists source cursors as &lt;localData&gt;/cursors/&lt;key&gt;.json. Written only after a successful store flush.</summary>
public sealed class CursorStore
{
    private readonly string _dir;
    private readonly ILog _log;

    public CursorStore(string localDataDir, ILog? log = null)
    {
        _dir = Path.Combine(localDataDir, "cursors");
        _log = log ?? NullLog.Instance;
    }

    public string PathFor(string key)
    {
        var safe = string.Concat(key.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(_dir, safe + ".json");
    }

    /// <summary>A missing or unreadable cursor yields null (= full re-enumeration; duplicates are absorbed by the store).</summary>
    public async Task<SourceCursor?> LoadAsync(string key, CancellationToken ct)
    {
        var path = PathFor(key);
        if (!File.Exists(path)) return null;
        try
        {
            var json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<SourceCursor>(json, SettingsService.JsonOptions);
        }
        catch (JsonException ex)
        {
            _log.Warn($"Cursor '{key}' unreadable, the account is processed from the start: {ex.Message}");
            return null;
        }
    }

    public Task SaveAsync(string key, SourceCursor cursor, CancellationToken ct) =>
        AtomicFile.WriteAllTextAsync(PathFor(key), JsonSerializer.Serialize(cursor, SettingsService.JsonOptions), ct);
}
