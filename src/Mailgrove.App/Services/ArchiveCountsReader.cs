using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.Services;

/// <summary>
/// What the archive holds for one account and how that relates to the mailbox (see <see cref="ArchiveCounts"/>). The real reader opens the
/// account's source map read-only; view models get none by default, so tests and the demo never touch a data folder.
/// </summary>
public interface IArchiveCountsReader
{
    /// <summary>Null if nothing has been archived for the account yet.</summary>
    ArchiveCounts? Read(AppSettings settings, string accountId);
}

public sealed class SourceMapCountsReader : IArchiveCountsReader
{
    public ArchiveCounts? Read(AppSettings settings, string accountId)
    {
        if (string.IsNullOrWhiteSpace(settings.LocalDataDir)) return null;
        try { return SourceMap.ReadCounts(settings.LocalDataDir, accountId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
