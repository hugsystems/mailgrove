using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>Checks a whole <see cref="AppSettings"/> (for "config validate" and before "config import"). Plain-language problems; empty = valid.</summary>
public static class ConfigurationValidator
{
    public static IReadOnlyList<string> Validate(AppSettings s)
    {
        var problems = new List<string>();
        problems.AddRange(StorageValidation.ValidateSet(s.Storages));

        foreach (var dup in s.Accounts.GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add(Loc.Format("Cfg.AccountExists", dup.Key));
        var groups = s.AccountGroups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var copies = s.RequiredStorages().Count(t => t.IsPackTarget);

        foreach (var a in s.Accounts)
        {
            var who = string.IsNullOrWhiteSpace(a.DisplayName) ? a.Id : a.DisplayName;
            if (string.IsNullOrWhiteSpace(a.Id)) problems.Add(Loc.Get("Storage.Invalid.NoId"));
            if (string.IsNullOrWhiteSpace(a.DisplayName)) problems.Add($"{a.Id}: {Loc.Get("Storage.Invalid.NoName")}");
            switch (a.Kind)
            {
                case SourceKind.Imap:
                    if (string.IsNullOrWhiteSpace(a.ImapHost)) problems.Add($"{who}: {Loc.Get("Storage.Invalid.NoHost")}");
                    if (a.ImapPort is < 1 or > 65535) problems.Add($"{who}: {Loc.Get("Storage.Invalid.PortRange")}");
                    if (string.IsNullOrWhiteSpace(a.CredentialTarget)) problems.Add($"{who}: {Loc.Get("Storage.Invalid.NoCredentials")}");
                    break;
                case SourceKind.PstFile:
                    if (string.IsNullOrWhiteSpace(a.PstFilePath)) problems.Add($"{who}: {Loc.Get("Cfg.PstPathMissing")}");
                    break;
                case SourceKind.OutlookStore:
                    if (string.IsNullOrWhiteSpace(a.OutlookStoreId) && string.IsNullOrWhiteSpace(a.OutlookStoreFilePath) && string.IsNullOrWhiteSpace(a.OutlookStoreDisplayName))
                        problems.Add($"{who}: {Loc.Get("Cfg.StoreMissing")}");
                    break;
            }
            if (a.AccountGroupId is { } g && !groups.Contains(g)) problems.Add($"{who}: {Loc.Format("Cfg.GroupUnknown", g)}");

            var r = a.Retention;
            if (r.ArchiveOlderThanDays < 0) problems.Add($"{who}: {Loc.Get("Cfg.DaysNegative")}");
            if (r.DeleteFromSourceAfterArchive)
            {
                if (ConfigurationRetention.DeleteBlockedReason(a) is { } blocked) problems.Add($"{who}: {blocked}");
                if (!s.CanDeleteFromSources()) problems.Add($"{who}: {Loc.Get("Cfg.DeleteNeedsStorage")}");
                if (r.DeleteOlderThanDays < ConfigurationRetention.MinDeleteDays) problems.Add($"{who}: {Loc.Format("Cfg.DeleteDaysClamped", ConfigurationRetention.MinDeleteDays)}");
                if (r.PermanentDelete && copies < 2) problems.Add($"{who}: {Loc.Format("Cfg.PermanentNeedsTwo", copies)}");
            }
        }

        if (s.Ui.Language is not ("system" or "en" or "de")) problems.Add(Loc.Get("Cfg.LanguageValue"));
        if (s.Integration.QuickSearchEnabled && ConfigurationEdits.NormalizeHotkey(s.Integration.QuickSearchHotkey) is null) problems.Add(Loc.Get("Cfg.HotkeyFormat"));
        if (s.PackTargetBytes < 1024 * 1024) problems.Add(Loc.Get("Cfg.PackSize"));
        return problems;
    }
}
