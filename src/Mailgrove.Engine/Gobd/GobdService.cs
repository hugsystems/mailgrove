using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine.Gobd;

/// <summary>A refused GoBD change. <see cref="Code"/> is a stable word for scripts (invalid, shorten, ...).</summary>
public sealed class GobdException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>What turning GoBD mode on did on the storage locations.</summary>
public sealed record GobdActivation(AppSettings Settings, IReadOnlyList<string> Anchored, IReadOnlyList<string> Skipped);

/// <summary>
/// The rules for switching GoBD mode (settings page and <c>mailgrove gobd on|off</c> use the same code) and the audit helper the engine calls.
/// Decision on turning off (documented in docs/gobd.md): it only stops new protection. Existing locks stay: a mail that is in the archive
/// keeps its deletion lock until <c>received + period</c>, and the period can no longer be shortened. Nothing is ever unlocked.
/// </summary>
public static class GobdService
{
    /// <summary>Pure: the settings with GoBD mode on. Throws <see cref="GobdException"/> for a period that is not 6, 8 or 10 or that would shorten a lock.</summary>
    public static AppSettings TurnOn(AppSettings s, int? years, DateTimeOffset now)
    {
        var current = s.GobdMode;
        var period = years ?? (current.LockActive ? current.RetentionYears : GobdSettings.DefaultRetentionYears);
        if (!GobdSettings.AllowedRetentionYears.Contains(period))
            throw new GobdException("invalid", Loc.Get("Gobd.BadYears"));
        if (current.LockActive && period < current.RetentionYears)
            throw new GobdException("shorten", Loc.Format("Gobd.CannotShorten", current.RetentionYears));
        return s with { Gobd = current with { Enabled = true, RetentionYears = period, EnabledAt = current.EnabledAt ?? now, DisabledAt = null } };
    }

    /// <summary>Pure: the settings with GoBD mode off (new protection stops, existing locks stay).</summary>
    public static AppSettings TurnOff(AppSettings s, DateTimeOffset now) =>
        s.GobdMode.Enabled ? s with { Gobd = s.GobdMode with { Enabled = false, DisabledAt = now } } : s;

    /// <summary>Folders of the pack targets that already hold an archive (format.json exists). Unreachable ones are left out.</summary>
    public static IReadOnlyList<string> Locations(AppSettings s) =>
        s.ActiveStorages().Where(t => t.IsPackTarget && t.HasLocation).Select(t => t.Path)
            .Where(p => File.Exists(Path.Combine(p, "format.json"))).ToList();

    /// <summary>Side effects of turning on: the chain anchor and the "gobdOn" audit entry on every location that holds an archive.</summary>
    public static GobdActivation Activate(AppSettings after)
    {
        var anchored = new List<string>();
        var skipped = new List<string>();
        foreach (var path in after.ActiveStorages().Where(t => t.IsPackTarget && t.HasLocation).Select(t => t.Path))
        {
            if (!File.Exists(Path.Combine(path, "format.json"))) { skipped.Add(path); continue; }   // no archive yet: the first flush anchors it
            try
            {
                ChainAnchors.Create(path);
                AuditLog.Append(path, AuditEvents.GobdOn, new { retentionYears = after.GobdMode.RetentionYears });
                anchored.Add(path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { skipped.Add(path); }   // an unreadable journal, a damaged audit log, a locked file: that location is anchored by its next archive run
        }
        return new GobdActivation(after, anchored, skipped);
    }

    /// <summary>Audit entry "gobdOff" on every reachable location (written whenever GoBD mode was on, so the switch is on record), with the reason if one was given.</summary>
    public static void RecordOff(AppSettings before, string? reason = null)
    {
        foreach (var path in Locations(before))
            AuditLog.TryAppend(path, AuditEvents.GobdOff, new { retentionYears = before.GobdMode.RetentionYears, locksStay = true, reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim() });
    }

    /// <summary>
    /// Audit helper for the engine: writes one entry on every reachable location while the GoBD lock is active (on, or off with locks staying:
    /// "off" stops only the chain and the read-only attribute, not the log). Never throws: a location that cannot be written is skipped (the next
    /// entry goes in once it is back). Returns the number of locations written.
    /// </summary>
    public static int Record(AppSettings s, string eventName, object? details = null)
    {
        if (!s.GobdMode.LockActive) return 0;
        var n = 0;
        foreach (var path in Locations(s))
            if (AuditLog.TryAppend(path, eventName, details)) n++;
        return n;
    }

    /// <summary>One old and new value of a setting, for the audit entry "settingsChange". Secrets are never written, only that they changed.</summary>
    public sealed record SettingChange(string Path, string? Old, string? New);

    private const int MaxChanges = 200;
    private const int MaxValueLength = 1500;
    private static readonly System.Text.RegularExpressions.Regex SecretName =
        new("password|passwd|secret|token|apikey|api-key|credential|privatekey", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Settings that differ, with old and new value, for every area including the GoBD block itself. Lists of objects that have an <c>id</c> (accounts, storages) are compared per id.</summary>
    public static IReadOnlyList<SettingChange> Changes(AppSettings before, AppSettings after)
    {
        var a = System.Text.Json.JsonSerializer.SerializeToNode(before with { Gobd = before.GobdMode }, SettingsService.JsonOptions);
        var b = System.Text.Json.JsonSerializer.SerializeToNode(after with { Gobd = after.GobdMode }, SettingsService.JsonOptions);
        var list = new List<SettingChange>();
        Diff("", a, b, list);
        return list;
    }

    private static void Diff(string path, System.Text.Json.Nodes.JsonNode? a, System.Text.Json.Nodes.JsonNode? b, List<SettingChange> into)
    {
        if (into.Count > MaxChanges) return;
        if (a is System.Text.Json.Nodes.JsonObject oa && b is System.Text.Json.Nodes.JsonObject ob)
        {
            foreach (var k in oa.Select(p => p.Key).Union(ob.Select(p => p.Key)).OrderBy(k => k, StringComparer.Ordinal))
                Diff(path.Length == 0 ? k : path + "." + k, oa[k], ob[k], into);
            return;
        }
        if (a is System.Text.Json.Nodes.JsonArray aa && b is System.Text.Json.Nodes.JsonArray ab && Keyed(aa) && Keyed(ab))
        {
            string Id(System.Text.Json.Nodes.JsonNode n) => n["id"]!.GetValue<string>();
            var ia = aa.ToDictionary(Id!, n => n!, StringComparer.Ordinal);
            var ib = ab.ToDictionary(Id!, n => n!, StringComparer.Ordinal);
            foreach (var id in ia.Keys.Union(ib.Keys).OrderBy(k => k, StringComparer.Ordinal))
                Diff($"{path}[{id}]", ia.GetValueOrDefault(id), ib.GetValueOrDefault(id), into);
            return;
        }
        if (a?.ToJsonString() == b?.ToJsonString()) return;
        into.Add(new SettingChange(path, Show(path, a), Show(path, b)));
    }

    private static bool Keyed(System.Text.Json.Nodes.JsonArray arr)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in arr)
            if (n is not System.Text.Json.Nodes.JsonObject o || o["id"] is not System.Text.Json.Nodes.JsonValue v || !v.TryGetValue<string>(out var id) || !ids.Add(id)) return false;
        return true;
    }

    private static string? Show(string path, System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null) return null;
        if (SecretName.IsMatch(path[(path.LastIndexOf('.') + 1)..])) return "***";
        var copy = node.DeepClone();
        Mask(copy);
        var text = copy.ToJsonString(CompactForAudit);
        return text.Length <= MaxValueLength ? text : text[..MaxValueLength] + "…";
    }

    private static readonly System.Text.Json.JsonSerializerOptions CompactForAudit = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void Mask(System.Text.Json.Nodes.JsonNode? node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject o:
                foreach (var k in o.Select(p => p.Key).ToList())
                    if (SecretName.IsMatch(k)) o[k] = "***"; else Mask(o[k]);
                break;
            case System.Text.Json.Nodes.JsonArray arr:
                foreach (var n in arr) Mask(n);
                break;
        }
    }

    /// <summary>
    /// The audit entry "settingsChange" after a settings save: which values changed, old and new (no secrets). Written to the locations of both the old and the
    /// new settings, while the GoBD lock is active before or after. Never throws.
    /// </summary>
    public static void RecordSettingsChange(AppSettings before, AppSettings after)
    {
        if (!before.GobdMode.LockActive && !after.GobdMode.LockActive) return;
        var changes = Changes(before, after);
        if (changes.Count == 0) return;
        var details = new
        {
            areas = changes.Select(c => c.Path.Split('.', '[')[0]).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
            changes = changes.Take(MaxChanges).Select(c => new { path = c.Path, old = c.Old, @new = c.New }).ToList(),
            truncated = changes.Count > MaxChanges ? true : (bool?)null,
        };
        foreach (var path in Locations(before).Concat(Locations(after)).Distinct(StringComparer.OrdinalIgnoreCase))
            AuditLog.TryAppend(path, AuditEvents.SettingsChange, details);
    }

    /// <summary>Names of the top-level settings areas that differ (GoBD block included).</summary>
    public static IReadOnlyList<string> ChangedAreas(AppSettings before, AppSettings after) =>
        Changes(before, after).Select(c => c.Path.Split('.', '[')[0]).Distinct().OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>The hash of the last journal line of a location: what "archiveRun" records, so a removed journal tail is noticed later.</summary>
    public static string? JournalHead(string locationPath)
    {
        var line = GobdJournalChain.TailLineOf(JournalFiles.List(locationPath));
        return line is null ? null : Mailgrove.Store.JournalChainHash.OfLine(line);
    }

    /// <summary>The audit entry at the end of an archive run, with each location's journal end.</summary>
    public static void RecordRun(AppSettings s, object details)
    {
        if (!s.GobdMode.LockActive) return;
        foreach (var path in Locations(s))
            AuditLog.TryAppend(path, AuditEvents.ArchiveRun, new { details, journalHead = JournalHead(path) });
    }

    /// <summary>The retention period that counts on a location: the higher of the local setting and every period the location's own audit log recorded.</summary>
    public static int EffectiveYears(string locationPath, GobdSettings g) =>
        Math.Max(g.LockActive ? g.RetentionYears : 0, AuditLog.RecordedRetentionYears(locationPath) ?? 0);

    /// <summary>The earliest day any mail in the archive may be removed, or null if the journal has no mail. For "gobd status".</summary>
    public static DateTimeOffset? EarliestUnlock(AppSettings s)
    {
        var g = s.GobdMode;
        var path = Locations(s).FirstOrDefault();
        if (path is null) return null;
        var years = EffectiveYears(path, g);
        if (years == 0) return null;
        DateTimeOffset? min = null;
        foreach (var f in JournalFiles.List(path))
            foreach (var (_, line) in JournalFiles.Lines(f))
            {
                if (!line.Contains("\"added\"", StringComparison.Ordinal)) continue;
                var d = ReceivedOf(line);
                if (d is not null && (min is null || d < min)) min = d;
            }
        return min is null ? null : GobdRetention.LockedUntil(min.Value, years);
    }

    internal static DateTimeOffset? ReceivedOf(string line) => GobdRetention.BasisOfLine(line);
}
