using System.Text.Json;
using System.Text.Json.Nodes;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>
/// settings.json as text: export, import, and generic "get" and "set" by key path ("schedule.mode"). The file has the same schema as
/// settings.json and contains no secrets (only names of Credential Manager entries). Nothing here writes to disk.
/// </summary>
public static class ConfigurationFile
{
    /// <summary>Top-level keys "config set" refuses: they have their own commands with their own safety rules.</summary>
    private static readonly string[] Guarded = ["accounts", "imports", "storages", "accountGroups", "localDataDir", "sharePath", "schemaVersion", "gobd"];

    public static string Export(AppSettings s) => JsonSerializer.Serialize(s, SettingsService.JsonOptions);

    public static JsonNode ToNode(AppSettings s) => JsonSerializer.SerializeToNode(s, SettingsService.JsonOptions)!;

    /// <summary>Parses a settings file. Throws <see cref="ConfigurationException"/> (invalid) for broken JSON or wrong types.</summary>
    public static AppSettings Parse(string json)
    {
        try
        {
            var s = JsonSerializer.Deserialize<AppSettings>(json, SettingsService.JsonOptions) ?? throw new JsonException("empty");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("not an object");
            // An older file is migrated the way SettingsService.Load does it.
            var hasStorages = root.TryGetProperty("storages", out var st) && st.ValueKind == JsonValueKind.Array;
            s = SettingsService.MigrateStorages(s, hasStorages);
            s = !root.TryGetProperty("schemaVersion", out _) ? SettingsService.MigrateToV2(s, root) : s;
            return ImportMigration.Apply(s);
        }
        catch (JsonException ex)
        {
            throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Format("Cfg.JsonInvalid", ex.Message.Split('\n')[0]));
        }
    }

    /// <summary>The value at <paramref name="path"/> (dots, camelCase) as JSON; throws not-found for an unknown key.</summary>
    public static JsonNode? Get(AppSettings s, string path)
    {
        JsonNode? node = ToNode(s);
        foreach (var part in Split(path))
        {
            node = node switch
            {
                JsonObject o when TryGetIgnoreCase(o, part, out var v) => v,
                JsonArray a when int.TryParse(part, out var i) && i >= 0 && i < a.Count => a[i],
                _ => throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cfg.KeyUnknown", path)),
            };
        }
        return node?.DeepClone();
    }

    /// <summary>Sets one value. <paramref name="value"/> is JSON ("true", "7", "\"daily\") or plain text for string values.</summary>
    public static ConfigurationChange Set(AppSettings s, string path, string value)
    {
        var parts = Split(path);
        if (Guarded.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Format("Cfg.KeyGuarded", parts[0]));
        var root = ToNode(s).AsObject();
        JsonObject parent = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!TryGetIgnoreCase(parent, parts[i], out var next) || next is not JsonObject child)
                throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cfg.KeyUnknown", path));
            parent = child;
        }
        var key = parent.Select(p => p.Key).FirstOrDefault(k => k.Equals(parts[^1], StringComparison.OrdinalIgnoreCase))
            ?? throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cfg.KeyUnknown", path));
        parent[key] = ParseValue(value, parent[key]);
        AppSettings updated;
        try { updated = root.Deserialize<AppSettings>(SettingsService.JsonOptions)!; }
        catch (JsonException) { throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Format("Cfg.ValueType", path)); }
        var problems = ConfigurationValidator.Validate(updated);
        if (problems.Count > 0) throw new ConfigurationException(ConfigurationCodes.Invalid, string.Join(" ", problems));
        return ConfigurationChange.Of(updated);
    }

    private static JsonNode? ParseValue(string value, JsonNode? current)
    {
        // A string setting takes the text as it is; everything else is JSON (true, 7, "x").
        if (current is JsonValue v && v.TryGetValue<string>(out _)) return JsonValue.Create(value);
        try { return JsonNode.Parse(value); }
        catch (JsonException) { return JsonValue.Create(value); }
    }

    private static bool TryGetIgnoreCase(JsonObject o, string key, out JsonNode? value)
    {
        foreach (var p in o)
            if (p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = null;
        return false;
    }

    private static string[] Split(string path)
    {
        var parts = (path ?? "").Split('.', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Get("Cfg.KeyMissing"));
        return parts;
    }
}
