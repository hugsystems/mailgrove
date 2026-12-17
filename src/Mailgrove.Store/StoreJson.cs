using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgrove.Contracts;

namespace Mailgrove.Store;

/// <summary>JSON settings for manifest, journal and format.json (camelCase, enums as strings, nulls omitted).</summary>
internal static class StoreJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep umlauts readable
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static readonly JsonSerializerOptions IndentedOptions = new(Options) { WriteIndented = true };
}

/// <summary>One line of manifest.jsonl inside a pack (flat, readable without the tool).</summary>
internal sealed record ManifestEntry
{
    public required string Sha256 { get; init; }
    public required string File { get; init; }               // "<sha256>.eml" or "<sha256>.msg"
    public required long Size { get; init; }
    public required MessageFormat Format { get; init; }
    public required string AccountId { get; init; }
    public required string FolderPath { get; init; }
    public required SourceKind Source { get; init; }
    public required string SourceItemId { get; init; }
    public DateTimeOffset? Date { get; init; }
    public string Subject { get; init; } = "";
    public string From { get; init; } = "";
    public IReadOnlyList<string> To { get; init; } = [];
    public IReadOnlyList<string> Cc { get; init; } = [];
    public string? MessageId { get; init; }
    public bool HasAttachments { get; init; }
    public required DateTimeOffset ArchivedAt { get; init; }

    public static ManifestEntry Create(MessageEnvelope e, string sha, long size, string file, DateTimeOffset archivedAt) => new()
    {
        Sha256 = sha,
        File = file,
        Size = size,
        Format = e.Format,
        AccountId = e.AccountId,
        FolderPath = e.FolderPath,
        Source = e.Source,
        SourceItemId = e.SourceItemId,
        Date = e.Date,
        Subject = e.Subject ?? "",
        From = e.From ?? "",
        To = e.To ?? [],
        Cc = e.Cc ?? [],
        MessageId = e.MessageIdHeader,
        HasAttachments = e.HasAttachments,
        ArchivedAt = archivedAt,
    };

    public MessageEnvelope ToEnvelope() => new()
    {
        AccountId = AccountId,
        FolderPath = FolderPath,
        Source = Source,
        SourceItemId = SourceItemId,
        Format = Format,
        Date = Date,
        Subject = Subject,
        From = From,
        To = To,
        Cc = Cc,
        MessageIdHeader = MessageId,
        HasAttachments = HasAttachments,
        Size = Size,
    };
}

/// <summary>format.json at the share root.</summary>
internal sealed record FormatInfo
{
    /// <summary>Always "mailtresor" (format identifier of version 1, unchanged by the product rename); "mailgrove" is also accepted when reading.</summary>
    public string Format { get; init; } = "mailtresor";
    public int Version { get; init; } = 1;
    /// <summary>Identity of this copy of the archive (one per storage target).</summary>
    public string? ArchiveId { get; init; }
    /// <summary>Shared by all copies (storage targets) of one archive. Absent in older archives: then it equals <see cref="ArchiveId"/>.</summary>
    public string? ArchiveSetId { get; init; }
    public DateTimeOffset? Created { get; init; }

    public string? EffectiveSetId => string.IsNullOrEmpty(ArchiveSetId) ? ArchiveId : ArchiveSetId;
}

/// <summary>Local marker: which archive the cached lookup belongs to.</summary>
internal sealed record CacheMeta(string? ArchiveId);
