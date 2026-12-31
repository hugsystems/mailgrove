using System.Security.Cryptography;
using System.Text;

namespace Mailgrove.Store;

/// <summary>
/// Hook for GoBD mode (W4/P4): lets the store write the hash chain into new journal lines and protect finished files.
/// The store knows nothing about GoBD rules; <c>Mailgrove.Engine.Gobd</c> implements this. With no hook (the default) the store
/// writes exactly the format of version 1 without <c>prev</c>.
/// </summary>
public interface IJournalChain
{
    /// <summary>
    /// Called before a journal file is written to <paramref name="locationPath"/>. Returns the hash (lower-case hex) the first new line
    /// must carry as <c>prev</c>, or null when the chain is off for this write (then no line gets a <c>prev</c>).
    /// May create the one-time chain anchor if the location has none yet.
    /// </summary>
    string? NextPrev(string locationPath);

    /// <summary>Set the read-only attribute on every finished pack and journal file (best effort; no claim of immutability).</summary>
    bool ProtectFinishedFiles { get; }

    /// <summary>Called before a tombstone ("forget") is written. Throws <see cref="ArchiveLockedException"/> while the retention period of the mail has not ended.</summary>
    void BeforeTombstone(string locationPath, string sha256);

    /// <summary>The same for many messages at once; throws before anything is written if one of them is still locked.</summary>
    void BeforeTombstones(string locationPath, IReadOnlyCollection<string> sha256)
    {
        foreach (var sha in sha256) BeforeTombstone(locationPath, sha);
    }
}

/// <summary>The mail may not be removed from the archive yet (GoBD mode: before received date + retention period).</summary>
public sealed class ArchiveLockedException(string sha256, DateTimeOffset until)
    : InvalidOperationException(Mailgrove.Localization.Loc.Format("Gobd.Locked", sha256, until.ToLocalTime().ToString("d", Mailgrove.Localization.Loc.Culture)))
{
    public string Sha256 { get; } = sha256;
    /// <summary>The day from which the mail may be removed.</summary>
    public DateTimeOffset Until { get; } = until;
}

/// <summary>The hash rule of the chain: SHA-256 of the line as written (UTF-8, without the line end), lower-case hex.</summary>
public static class JournalChainHash
{
    public static string OfLine(string line) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line))).ToLowerInvariant();
}
