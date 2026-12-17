using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>Turns settings targets into the store's view of them (A3: IMAP targets carry their connection data, the password stays in the Credential Manager).</summary>
public static class StoreTargets
{
    /// <summary>Pack targets (local folder, SMB) first in the given order, local before network; IMAP targets after them, in the given order.</summary>
    public static IReadOnlyList<StorageTarget> Order(IEnumerable<StorageTarget> targets) =>
        targets.Select((t, i) => (t, i))
            .OrderBy(x => x.t.IsImap ? 2 : x.t.Kind == StorageKind.LocalFolder ? 0 : 1).ThenBy(x => x.i)
            .Select(x => x.t).ToList();

    public static StoreTarget ToStoreTarget(StorageTarget t, ICredentialStore credentials)
    {
        if (!t.IsImap) return new StoreTarget(t.Id, t.DisplayName, t.Path.Trim(), t.Required);
        var credentialTarget = t.CredentialTarget;
        var options = new ImapStoreOptions(
            (t.ImapHost ?? "").Trim(), t.ImapPort, t.ImapSsl, string.IsNullOrWhiteSpace(t.ImapUser) ? null : t.ImapUser!.Trim(),
            string.IsNullOrWhiteSpace(t.ImapBaseFolder) ? StorageTarget.DefaultImapBaseFolder : t.ImapBaseFolder.Trim().Trim('/'),
            () => string.IsNullOrWhiteSpace(credentialTarget) ? null : credentials.Read(credentialTarget));
        return new StoreTarget(t.Id, t.DisplayName, StorageTarget.ImapAddress(t.ImapHost, t.ImapPort, t.ImapUser, t.ImapBaseFolder), t.Required, options);
    }

    /// <summary>Folder name of an account on IMAP targets: its display name (falls back to the id).</summary>
    public static Func<string, string> AccountNames(AppSettings s)
    {
        var names = s.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.DisplayName))
            .GroupBy(a => a.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().DisplayName, StringComparer.Ordinal);
        return id => names.TryGetValue(id, out var n) ? n : id;
    }
}
