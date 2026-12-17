using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Updates;

/// <summary>What the user decided about updates. Own file (updates.json next to settings.json); the archive settings stay untouched.</summary>
public sealed record UpdatePreferences
{
    /// <summary>Look for updates at start and every 6 hours. On by default.</summary>
    public bool AutoCheck { get; init; } = true;
    /// <summary>Download in the background and install when the app is closed next. Off by default (like Sparkle).</summary>
    public bool AutoInstall { get; init; }
    /// <summary>Version the user chose "Skip this version" for. A newer version asks again.</summary>
    public string? SkippedVersion { get; init; }
    /// <summary>"Remind me later": no dialog before this moment.</summary>
    public DateTimeOffset? RemindAfter { get; init; }
    /// <summary>Set when an update was installed silently; the next start tells the user once and clears it.</summary>
    public string? SilentlyInstalledFrom { get; init; }
}

public sealed class UpdatePreferencesStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private readonly string _path;

    public UpdatePreferencesStore(string? path = null) =>
        _path = path ?? Path.Combine(AppSettings.DefaultLocalDataDir, "updates.json");

    public UpdatePreferences Load()
    {
        try { return File.Exists(_path) ? JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(_path), Json) ?? new() : new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(UpdatePreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(preferences, Json));
        File.Move(temp, _path, true);
    }

    public UpdatePreferences Update(Func<UpdatePreferences, UpdatePreferences> change)
    {
        var next = change(Load());
        Save(next);
        return next;
    }
}

/// <summary>An update that was found: the version, the notes of every version in between, and the handle the client needs to install it.</summary>
public sealed record UpdateOffer(string CurrentVersion, string Version, IReadOnlyList<ReleaseNote> Notes, bool Critical, object Handle);

public sealed record ReleaseNote(string Version, string Markdown);

public static class UpdatePolicy
{
    public static readonly TimeSpan RemindDelay = TimeSpan.FromHours(24);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    /// <summary>
    /// Does an automatic check show the dialog? A manual check always does. "Skip this version" holds until a newer version comes,
    /// except for a critical release, which cannot be skipped. "Remind me later" holds for 24 hours.
    /// </summary>
    public static bool ShouldShow(UpdateOffer offer, UpdatePreferences preferences, DateTimeOffset now, bool manual)
    {
        if (manual) return true;
        if (!offer.Critical && string.Equals(preferences.SkippedVersion, offer.Version, StringComparison.OrdinalIgnoreCase)) return false;
        if (preferences.RemindAfter is { } until && now < until) return false;
        return true;
    }

    public static UpdatePreferences Skip(UpdatePreferences p, UpdateOffer offer) =>
        offer.Critical ? p : p with { SkippedVersion = offer.Version, RemindAfter = null };

    public static UpdatePreferences Remind(UpdatePreferences p, DateTimeOffset now) => p with { RemindAfter = now + RemindDelay };

    /// <summary>Newer versions first. Compares x.y.z numerically; text after a dash (pre-release) is ignored.</summary>
    public static int CompareVersions(string a, string b) => Parse(a).CompareTo(Parse(b));

    private static Version Parse(string v)
    {
        var core = v.Split('-', '+')[0];
        return Version.TryParse(core, out var parsed) ? parsed : new Version(0, 0);
    }
}
