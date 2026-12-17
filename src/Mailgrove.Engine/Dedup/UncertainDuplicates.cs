using System.Text.Json;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>Two stored copies that might be the same message. Nothing was merged; the user or a later tool can decide.</summary>
public sealed record UncertainPair(
    DateTimeOffset RecordedAt, string AccountId, string FolderPath, string SourceItemId, string? Subject, DateTimeOffset? Date,
    string ExistingSha, string NewSha);

/// <summary>
/// The list of messages the secondary dedup could not identify with certainty (no Message-ID, same normalized headers as an archived
/// message, different bytes). Both copies are kept. One JSON line per pair in &lt;localData&gt;/dedup-uncertain.jsonl; read it for the report.
/// </summary>
public static class UncertainDuplicates
{
    private static readonly object Gate = new();

    public static string PathFor(string localDataDir) => Path.Combine(localDataDir, "dedup-uncertain.jsonl");

    public static void Append(string localDataDir, UncertainPair pair)
    {
        var line = JsonSerializer.Serialize(pair, SettingsService.CompactJsonOptions) + "\n";
        lock (Gate)
        {
            Directory.CreateDirectory(localDataDir);
            File.AppendAllText(PathFor(localDataDir), line);
        }
    }

    public static IReadOnlyList<UncertainPair> Read(string localDataDir)
    {
        var path = PathFor(localDataDir);
        if (!File.Exists(path)) return [];
        var list = new List<UncertainPair>();
        lock (Gate)
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<UncertainPair>(line, SettingsService.JsonOptions) is { } p) list.Add(p); }
                catch (JsonException) { /* a torn last line after a crash: skip it */ }
            }
        }
        return list;
    }
}
