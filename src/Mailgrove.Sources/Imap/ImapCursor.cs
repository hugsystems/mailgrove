using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailgrove.Sources.Imap;

/// <summary>Per-folder IMAP progress: highest UID fully handled for the given UIDVALIDITY.</summary>
internal sealed record ImapFolderCursor(
    [property: JsonPropertyName("uidValidity")] uint UidValidity,
    [property: JsonPropertyName("lastUid")] uint LastUid);

/// <summary>Cursor state is JSON: { "INBOX": { "uidValidity": 1, "lastUid": 42 }, ... } keyed by folder path.</summary>
internal static class ImapCursorSerializer
{
    public static Dictionary<string, ImapFolderCursor> Parse(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
            return new Dictionary<string, ImapFolderCursor>(StringComparer.Ordinal);
        var parsed = JsonSerializer.Deserialize<Dictionary<string, ImapFolderCursor>>(state);
        return parsed is null
            ? new Dictionary<string, ImapFolderCursor>(StringComparer.Ordinal)
            : new Dictionary<string, ImapFolderCursor>(parsed, StringComparer.Ordinal);
    }

    public static string Serialize(IReadOnlyDictionary<string, ImapFolderCursor> state) =>
        JsonSerializer.Serialize(state);
}
