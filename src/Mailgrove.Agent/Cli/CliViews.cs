using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Cli;

public sealed record RetentionView(int ArchiveOlderThanDays, bool DeleteFromSource, int DeleteOlderThanDays, bool PermanentDelete, string? DeleteBlockedReason);

public sealed record AccountView(string Id, string DisplayName, string Kind, bool Enabled, string? Host, int? Port, bool? Ssl, string? EmailAddress,
    string? Group, bool OneTimeImport, string? PstFile, string? CredentialTarget, bool? CredentialStored, RetentionView Retention, bool IncludeTrash = true);

public sealed record StorageView(string Id, string DisplayName, string Kind, string Path, bool Required, bool Enabled, string? Host, int? Port, bool? Ssl,
    string? User, string? BaseFolder, string? CredentialTarget, bool? CredentialStored);

/// <summary>The shapes of accounts, storage locations and retention in the JSON output (stable, documented in docs/cli.md). Never contains a secret.</summary>
public static class CliViews
{
    public static string KindName(SourceKind k) => k switch { SourceKind.Imap => "imap", SourceKind.PstFile => "pst", _ => "outlook" };

    public static string KindName(StorageKind k) => k switch { StorageKind.LocalFolder => "local", StorageKind.SmbShare => "smb", _ => "imap" };

    public static RetentionView Retention(AccountSettings a) =>
        new(a.Retention.ArchiveOlderThanDays, a.Retention.DeleteFromSourceAfterArchive, a.Retention.DeleteOlderThanDays, a.Retention.PermanentDelete,
            ConfigurationRetention.DeleteBlockedReason(a));

    public static AccountView Account(AppSettings s, AccountSettings a, ICredentialStore? credentials)
    {
        var group = a.AccountGroupId is null ? null : AccountGroups.GroupNameOf(s, a);
        bool? stored = a.Kind == SourceKind.Imap && credentials is not null && !string.IsNullOrWhiteSpace(a.CredentialTarget) ? Stored(credentials, a.CredentialTarget!) : null;
        return new AccountView(a.Id, a.DisplayName, KindName(a.Kind), a.Enabled, a.ImapHost, a.Kind == SourceKind.Imap ? a.ImapPort : null,
            a.Kind == SourceKind.Imap ? a.ImapSsl : null, a.EmailAddress, group, a.OneTimeImport, a.PstFilePath, a.CredentialTarget, stored, Retention(a), a.IncludeTrash);
    }

    public static StorageView Storage(StorageTarget t, ICredentialStore? credentials)
    {
        bool? stored = !string.IsNullOrWhiteSpace(t.CredentialTarget) && credentials is not null ? Stored(credentials, t.CredentialTarget!) : null;
        return new StorageView(t.Id, t.DisplayName, KindName(t.Kind), t.Path, t.Required, t.Enabled, t.IsImap ? t.ImapHost : null,
            t.IsImap ? t.ImapPort : null, t.IsImap ? t.ImapSsl : null, t.IsImap ? t.ImapUser : null, t.IsImap ? t.ImapBaseFolder : null, t.CredentialTarget, stored);
    }

    private static bool? Stored(ICredentialStore credentials, string target)
    {
        try { return credentials.Read(target) is not null; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException) { return null; }
    }

    public static string YesNo(bool value) => value ? Loc.Get("Cli.Yes") : Loc.Get("Cli.No");
}
