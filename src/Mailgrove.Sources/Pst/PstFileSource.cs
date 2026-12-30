using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailgrove.Contracts;
using XstReader;

namespace Mailgrove.Sources.Pst;

/// <summary>Resume position inside a PST: folders are numbered in a stable depth-first order.</summary>
internal sealed record PstCursorState(
    [property: JsonPropertyName("folderIndex")] int FolderIndex,
    [property: JsonPropertyName("folderPath")] string FolderPath,
    [property: JsonPropertyName("index")] int Index);

/// <summary>
/// Reads a PST/OST directly with XstReader (no Outlook needed), folder by folder and message by message.
/// Output format is .eml, rebuilt from the MAPI properties (see <see cref="PstEmlBuilder"/>), because XstReader
/// cannot write .msg. Cursor = folder index + path + number of messages already handled in that folder.
/// The source file is opened read-only and never modified. It does not implement IDeletableSource.
/// </summary>
public sealed class PstFileSource : IMailSource
{
    private static readonly string[] SkippedRootSegments =
    [
        "Root", "Root - Mailbox", "IPM_SUBTREE", "Top of Personal Folders", "Top of Outlook data file",
        "Oberste Ebene der persönlichen Ordner", "Oberste Ebene der Outlook-Datendatei",   // L10N-DATA: root folder names of German Outlook
    ];

    private readonly string _accountId;
    private readonly string _pstPath;
    private readonly object _lock = new();
    private PstCursorState? _state;

    public PstFileSource(string accountId, string pstFilePath)
    {
        _accountId = accountId ?? throw new ArgumentNullException(nameof(accountId));
        _pstPath = pstFilePath ?? throw new ArgumentNullException(nameof(pstFilePath));
    }

    public PstFileSource(AccountSettings account)
        : this(account.Id, account.PstFilePath ?? throw new ArgumentException("PstFilePath missing", nameof(account)))
    {
    }

    public SourceKind Kind => SourceKind.PstFile;

    public SourceCursor CurrentCursor
    {
        get
        {
            lock (_lock)
                return new SourceCursor(_accountId, _state is null ? "" : JsonSerializer.Serialize(_state));
        }
    }

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(
        SourceCursor? cursor, SourceFilter filter, [EnumeratorCancellation] CancellationToken ct)
    {
        var resume = string.IsNullOrWhiteSpace(cursor?.State) ? null : JsonSerializer.Deserialize<PstCursorState>(cursor!.State);
        lock (_lock)
            _state = resume;

        using var handle = new XstFileHandle(_pstPath);
        var folderIndex = -1;

        // A PST that keeps growing (Outlook delivers POP3 mail into it, folders get added) can shift the folder numbering. A resume
        // position whose folder no longer has the recorded path is not trusted: start over, the store de-duplicates by hash.
        var folders = WalkFolders(handle.File.RootFolder, "").ToList();
        if (resume is { FolderPath.Length: > 0 } && (resume.FolderIndex >= folders.Count || !string.Equals(folders[resume.FolderIndex].Path, resume.FolderPath, StringComparison.Ordinal)))
        {
            resume = null;
            lock (_lock) _state = null;
        }

        foreach (var (folder, path) in folders)
        {
            folderIndex++;
            ct.ThrowIfCancellationRequested();
            if (resume is not null && folderIndex < resume.FolderIndex)
                continue;
            // Deleted Items are not archived; the folder index still advances so existing cursors stay valid.
            if (PstFolderFilter.IsDeletedItems(path) || PstFolderFilter.IsExcluded(path, filter.ExcludedFolders))
                continue;

            var skip = 0;
            if (resume is not null && folderIndex == resume.FolderIndex)
            {
                // An empty path means "start of this folder" (previous folder finished); a mismatch was handled above.
                skip = resume.Index;
            }

            var index = 0;
            foreach (var message in folder.Messages)
            {
                ct.ThrowIfCancellationRequested();
                var current = index++;
                if (current < skip)
                    continue;

                if (!PstMessageInfo.IsMailLike(message) || !PstMessageInfo.IsOlderThan(message, filter.OlderThan))
                {
                    SetState(folderIndex, path, index);
                    continue;
                }

                var itemId = $"{folderIndex}:{current}";
                var envelope = PstMessageInfo.BuildEnvelope(_accountId, path, itemId, message);
                var captured = message;
                yield return new SourceMessage(envelope, _ => Task.FromResult(PstEmlBuilder.Export(captured, $"{_accountId}/{itemId}")));

                // Consumer is done with the item (it asks for the next one).
                SetState(folderIndex, path, index);
            }

            // Folder finished: next start position is the beginning of the following folder.
            // NOTE: XstElement.ClearContents() is deliberately never called: it starts a new thread plus a full
            // GC.Collect() per call and can touch the file after Dispose (crashed the test host). XstReader's
            // folder.Messages is a deferred table read that creates fresh message objects per enumeration,
            // so nothing accumulates while we stream.
            SetState(folderIndex + 1, "", 0);
            await Task.Yield();
        }
    }

    private void SetState(int folderIndex, string path, int index)
    {
        lock (_lock)
            _state = new PstCursorState(folderIndex, path, index);
    }

    /// <summary>Depth-first, stable order. Paths are '/' separated and without the technical root segments.</summary>
    internal static IEnumerable<(XstFolder Folder, string Path)> WalkFolders(XstFolder folder, string parentPath)
    {
        foreach (var child in folder.Folders)
        {
            var name = (child.DisplayName ?? "").Replace('/', '_');
            var path = parentPath.Length == 0 ? name : parentPath + "/" + name;
            var visiblePath = StripTechnicalRoots(path);
            yield return (child, visiblePath);
            foreach (var sub in WalkFolders(child, path))
                yield return sub;
        }
    }

    internal static string StripTechnicalRoots(string path)
    {
        var segments = path.Split('/');
        var skip = 0;
        while (skip < segments.Length - 1 && SkippedRootSegments.Contains(segments[skip], StringComparer.OrdinalIgnoreCase))
            skip++;
        return string.Join('/', segments.Skip(skip));
    }
}

internal static class PstFolderFilter
{
    private static readonly string[] DeletedItemsNames = ["Deleted Items", "Gelöschte Elemente", "Gelöschte Objekte"];   // L10N-DATA: folder names of German Outlook

    /// <summary>The top-level "Deleted Items" folder (English/German names) and everything below it.</summary>
    public static bool IsDeletedItems(string path) =>
        DeletedItemsNames.Any(n => path.Equals(n, StringComparison.OrdinalIgnoreCase) ||
                                   path.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase));

    private static readonly string[] SentItemsNames = ["Sent Items", "Sent", "Sent Mail", "Sent Messages", "Gesendete Elemente", "Gesendete Objekte", "Gesendet"];   // L10N-DATA: folder names of German Outlook

    /// <summary>A "Sent Items" folder (English/German names) at any level, or below one.</summary>
    public static bool IsSentItems(string path) =>
        path.Split('/').Any(seg => SentItemsNames.Any(n => seg.Equals(n, StringComparison.OrdinalIgnoreCase)));

    public static bool IsExcluded(string path, IReadOnlyList<string> excluded) =>
        excluded.Any(e =>
            path.Equals(e, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(e.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
}
