using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>
/// Result of a configuration change: the new settings (nothing is saved here), warnings for the person (or agent) that makes the change,
/// and whether the change deletes or overwrites something. Destructive changes need an explicit confirmation (<c>--yes</c> in the CLI).
/// </summary>
public sealed record ConfigurationChange(AppSettings Settings, IReadOnlyList<string> Warnings, bool Destructive = false, string? DestructiveReason = null)
{
    public static ConfigurationChange Of(AppSettings settings, params string[] warnings) => new(settings, warnings);
}

public sealed record ImapAccountRequest(string Host, string? Id = null, string? DisplayName = null, int Port = 993, bool Ssl = true,
    string? EmailAddress = null, string? CredentialTarget = null);

public sealed record AccountEdit(string? DisplayName = null, bool? Enabled = null, string? Host = null, int? Port = null, bool? Ssl = null,
    string? EmailAddress = null, IReadOnlyList<string>? ExcludedFolders = null, bool? IncludeTrash = null);

public sealed record StorageRequest(StorageKind Kind, string DisplayName, string? Path = null, string? Id = null, bool Required = true,
    string? Host = null, int Port = StorageTarget.DefaultImapPort, bool Ssl = true, string? User = null, string BaseFolder = StorageTarget.DefaultImapBaseFolder,
    bool HasCredential = false);

public sealed record StorageEdit(string? DisplayName = null, string? Path = null, bool? Required = null, bool? Enabled = null,
    string? Host = null, int? Port = null, bool? Ssl = null, string? User = null, string? BaseFolder = null);

/// <summary>
/// The rules behind every change of the configuration, as pure functions on <see cref="AppSettings"/>. The CLI calls
/// them; the GUI shares the same validation (<see cref="StorageValidation"/>, <see cref="AccountGroups"/>). Nothing here writes to disk.
/// </summary>
public static class ConfigurationEdits
{
    // ------------------------------------------------------------------ accounts

    public static ConfigurationChange AddImapAccount(AppSettings s, ImapAccountRequest r)
    {
        var host = (r.Host ?? "").Trim();
        if (HostProblem(host) is { } hostProblem) throw Invalid(hostProblem);
        if (r.Port is < 1 or > 65535) throw Invalid(Loc.Get("Storage.Invalid.PortRange"));
        var id = NewAccountId(s, r.Id, r.DisplayName ?? r.EmailAddress ?? host);
        var account = new AccountSettings
        {
            Id = id,
            DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? (r.EmailAddress ?? host) : r.DisplayName.Trim(),
            Kind = SourceKind.Imap,
            ImapHost = host,
            ImapPort = r.Port,
            ImapSsl = r.Ssl,
            EmailAddress = string.IsNullOrWhiteSpace(r.EmailAddress) ? null : r.EmailAddress.Trim(),
            CredentialTarget = string.IsNullOrWhiteSpace(r.CredentialTarget) ? CredentialTargets.ForAccount(id) : r.CredentialTarget.Trim(),
        };
        return WithAccounts(s, s.Accounts.Append(account).ToList());
    }

    /// <summary>
    /// A PST file: <paramref name="oneTime"/> = import once. That is no account any more (U1): it becomes an import entry
    /// (<see cref="AddImport"/>). Otherwise the PST is archived continuously as an account.
    /// </summary>
    public static ConfigurationChange AddPstAccount(AppSettings s, string pstPath, string? id = null, string? displayName = null, bool oneTime = false)
    {
        if (oneTime) return AddImport(s, pstPath, null, displayName);
        if (string.IsNullOrWhiteSpace(pstPath)) throw Invalid(Loc.Get("Cfg.PstPathMissing"));
        var full = System.IO.Path.GetFullPath(pstPath.Trim());
        if (!File.Exists(full)) throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cli.PstNotFound", full));
        var name = string.IsNullOrWhiteSpace(displayName) ? System.IO.Path.GetFileNameWithoutExtension(full) : displayName.Trim();
        var account = new AccountSettings
        {
            Id = NewAccountId(s, id, name),
            DisplayName = name,
            Kind = SourceKind.PstFile,
            PstFilePath = full,
            OneTimeImport = oneTime,
        };
        return WithAccounts(s, s.Accounts.Append(account).ToList());
    }

    /// <summary>
    /// A one-time PST import (U1): an entry in <see cref="AppSettings.Imports"/>, never an account. The same file again reuses its entry
    /// (same id, so the cursor key is the same and a cancelled import continues). A given address replaces the old one; no address keeps it.
    /// </summary>
    public static ConfigurationChange AddImport(AppSettings s, string pstPath, string? address, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(pstPath)) throw Invalid(Loc.Get("Cfg.PstPathMissing"));
        var full = System.IO.Path.GetFullPath(pstPath.Trim());
        if (!File.Exists(full)) throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cli.PstNotFound", full));
        // U6: one import can belong to several addresses ("a@x.com, b@x.com"); the first is the main one.
        var addresses = ParseAddresses(address);

        var existing = s.Imports.FirstOrDefault(i => string.Equals(System.IO.Path.GetFullPath(i.PstFilePath), full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var updated = addresses.Count > 0 ? existing with { EmailAddress = addresses[0], ExtraAddresses = addresses.Skip(1).ToList() } : existing;
            return ConfigurationChange.Of(s with { Imports = s.Imports.Select(i => i.Id == existing.Id ? updated : i).ToList() });
        }
        var name = string.IsNullOrWhiteSpace(displayName) ? System.IO.Path.GetFileName(full) : displayName.Trim();
        var taken = s.Accounts.Select(a => a.Id).Concat(s.Imports.Select(i => i.Id));
        var entry = new ImportEntry
        {
            Id = UniqueId("import-" + AccountIds.Slug(System.IO.Path.GetFileNameWithoutExtension(full)), taken),
            DisplayName = name,
            PstFilePath = full,
            EmailAddress = addresses.Count > 0 ? addresses[0] : null,
            ExtraAddresses = addresses.Skip(1).ToList(),
        };
        return ConfigurationChange.Of(s with { Imports = s.Imports.Append(entry).ToList() });
    }

    private static IReadOnlyList<string> ParseAddresses(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return [];
        return AddressGroups.ParseList(address, out var bad) ?? throw Invalid(Loc.Format("Cfg.AddressInvalid", bad ?? address.Trim()));
    }

    /// <summary>
    /// U6: changes the address of an import afterwards (empty or null = no address, the import goes to "Other sources"; "a@x.com, b@x.com" = several addresses). The archived emails are
    /// not touched; the address view follows the settings, so the import appears under its new address the next time the tree is built.
    /// </summary>
    public static ConfigurationChange SetImportAddress(AppSettings s, string id, string? address)
    {
        var entry = s.Imports.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cfg.ImportUnknown", id));
        var addresses = ParseAddresses(address);
        var updated = entry with { EmailAddress = addresses.Count > 0 ? addresses[0] : null, ExtraAddresses = addresses.Skip(1).ToList() };
        return ConfigurationChange.Of(s with { Imports = s.Imports.Select(i => i.Id == entry.Id ? updated : i).ToList() });
    }

    /// <summary>Removes only the import entry. The archived emails stay (the archive is append-only) and the PST file is never touched.</summary>
    public static ConfigurationChange RemoveImport(AppSettings s, string id)
    {
        var entry = s.Imports.FirstOrDefault(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cfg.ImportUnknown", id));
        return new ConfigurationChange(s with { Imports = s.Imports.Where(i => i.Id != entry.Id).ToList() }, [], true,
            Loc.Format("Cfg.RemoveImportReason", entry.DisplayName));
    }

    /// <summary>A store of the classic Outlook profile (found with "account discover"), identified by store id or file path.</summary>
    public static ConfigurationChange AddOutlookAccount(AppSettings s, string? storeId, string? storeFilePath, string displayName, string? id = null,
        string? emailAddress = null)
    {
        if (string.IsNullOrWhiteSpace(storeId) && string.IsNullOrWhiteSpace(storeFilePath)) throw Invalid(Loc.Get("Cfg.StoreMissing"));
        if (string.IsNullOrWhiteSpace(displayName)) throw Invalid(Loc.Get("Storage.Invalid.NoName"));
        var account = new AccountSettings
        {
            Id = NewAccountId(s, id, displayName),
            DisplayName = displayName.Trim(),
            Kind = SourceKind.OutlookStore,
            OutlookStoreId = string.IsNullOrWhiteSpace(storeId) ? null : storeId.Trim(),
            OutlookStoreFilePath = string.IsNullOrWhiteSpace(storeFilePath) ? null : storeFilePath.Trim(),
            OutlookStoreDisplayName = displayName.Trim(),
            EmailAddress = string.IsNullOrWhiteSpace(emailAddress) ? null : emailAddress.Trim(),
        };
        return WithAccounts(s, s.Accounts.Append(account).ToList());
    }

    public static ConfigurationChange SetAccount(AppSettings s, string id, AccountEdit e)
    {
        var a = FindAccount(s, id);
        if (e.Host is not null || e.Port is not null || e.Ssl is not null)
        {
            if (a.Kind != SourceKind.Imap) throw Invalid(Loc.Format("Cfg.NotImapAccount", a.Id));
            if (e.Host is not null && HostProblem(e.Host.Trim()) is { } hp) throw Invalid(hp);
            if (e.Port is < 1 or > 65535) throw Invalid(Loc.Get("Storage.Invalid.PortRange"));
        }
        if (e.DisplayName is not null && string.IsNullOrWhiteSpace(e.DisplayName)) throw Invalid(Loc.Get("Storage.Invalid.NoName"));
        var updated = a with
        {
            DisplayName = e.DisplayName?.Trim() ?? a.DisplayName,
            Enabled = e.Enabled ?? a.Enabled,
            ImapHost = e.Host?.Trim() ?? a.ImapHost,
            ImapPort = e.Port ?? a.ImapPort,
            ImapSsl = e.Ssl ?? a.ImapSsl,
            EmailAddress = e.EmailAddress is null ? a.EmailAddress : (string.IsNullOrWhiteSpace(e.EmailAddress) ? null : e.EmailAddress.Trim()),
            ExcludedFolders = e.ExcludedFolders ?? a.ExcludedFolders,
            IncludeTrash = e.IncludeTrash ?? a.IncludeTrash,
        };
        return WithAccounts(s, s.Accounts.Select(x => x.Id == a.Id ? updated : x).ToList());
    }

    /// <summary>Removes the account from the settings. The archive and the index keep its mails. Destructive: the schedule no longer archives it.</summary>
    public static ConfigurationChange RemoveAccount(AppSettings s, string id)
    {
        var a = FindAccount(s, id);
        var without = a.AccountGroupId is null ? s : AccountGroups.Unmerge(s, a.Id);
        var result = without with { Accounts = without.Accounts.Where(x => x.Id != a.Id).ToList() };
        return new ConfigurationChange(result, [], true, Loc.Format("Cfg.RemoveAccountReason", a.DisplayName));
    }

    public static ConfigurationChange MergeAccounts(AppSettings s, IReadOnlyList<string> ids, string? groupName)
    {
        if (ids.Count < 2) throw Invalid(Loc.Get("Cfg.MergeNeedsTwo"));
        foreach (var id in ids) FindAccount(s, id);
        return ConfigurationChange.Of(AccountGroups.Merge(s, ids, groupName));
    }

    public static ConfigurationChange UnmergeAccount(AppSettings s, string accountId)
    {
        var a = FindAccount(s, accountId);
        if (a.AccountGroupId is null) throw Invalid(Loc.Format("Cfg.NotGrouped", a.Id));
        return ConfigurationChange.Of(AccountGroups.Unmerge(s, a.Id));
    }

    public static ConfigurationChange RenameGroup(AppSettings s, string groupId, string displayName)
    {
        if (s.AccountGroups.All(g => g.Id != groupId)) throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cfg.GroupUnknown", groupId));
        if (string.IsNullOrWhiteSpace(displayName)) throw Invalid(Loc.Get("Storage.Invalid.NoName"));
        return ConfigurationChange.Of(AccountGroups.Rename(s, groupId, displayName.Trim()));
    }

    public static AccountSettings FindAccount(AppSettings s, string id) =>
        s.Accounts.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cli.AccountUnknown", id));

    // ------------------------------------------------------------------ storage locations

    public static ConfigurationChange AddStorage(AppSettings s, StorageRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.DisplayName)) throw Invalid(Loc.Get("Storage.Invalid.NoName"));
        var id = string.IsNullOrWhiteSpace(r.Id) ? UniqueId(AccountIds.Slug(r.DisplayName), s.Storages.Select(t => t.Id)) : r.Id.Trim();
        if (s.Storages.Any(t => t.Id == id)) throw new ConfigurationException(ConfigurationCodes.Exists, Loc.Format("Cfg.StorageExists", id));
        StorageTarget target;
        if (r.Kind == StorageKind.Imap)
        {
            target = StorageTarget.CreateImap(id, r.DisplayName.Trim(), (r.Host ?? "").Trim(), CredentialTargets.ForImapStorage(id), r.User, r.Port, r.Ssl, r.BaseFolder, r.Required);
        }
        else
        {
            var path = (r.Path ?? "").Trim();
            var unc = path.StartsWith(@"\\", StringComparison.Ordinal);
            if (r.Kind == StorageKind.SmbShare && !unc) throw Invalid(Loc.Get("Cfg.SmbNeedsUnc"));
            target = new StorageTarget
            {
                Id = id,
                DisplayName = r.DisplayName.Trim(),
                Kind = r.Kind,
                Path = path,
                CredentialTarget = r.Kind == StorageKind.SmbShare && r.HasCredential ? CredentialTargets.ForStorage(id) : null,
                Required = r.Required,
            };
        }
        return WithStorages(s, s.Storages.Append(target).ToList(), requireValid: target);
    }

    public static ConfigurationChange SetStorage(AppSettings s, string id, StorageEdit e)
    {
        var t = FindStorage(s, id);
        if (!t.IsImap && (e.Host is not null || e.Port is not null || e.Ssl is not null || e.User is not null || e.BaseFolder is not null))
            throw Invalid(Loc.Format("Cfg.NotImapStorage", t.Id));
        if (t.IsImap && e.Path is not null) throw Invalid(Loc.Format("Cfg.ImapHasNoPath", t.Id));
        var updated = t with
        {
            DisplayName = e.DisplayName?.Trim() ?? t.DisplayName,
            Path = e.Path?.Trim() ?? t.Path,
            Required = e.Required ?? t.Required,
            Enabled = e.Enabled ?? t.Enabled,
            ImapHost = e.Host?.Trim() ?? t.ImapHost,
            ImapPort = e.Port ?? t.ImapPort,
            ImapSsl = e.Ssl ?? t.ImapSsl,
            ImapUser = e.User is null ? t.ImapUser : (string.IsNullOrWhiteSpace(e.User) ? null : e.User.Trim()),
            ImapBaseFolder = e.BaseFolder?.Trim().Trim('/') ?? t.ImapBaseFolder,
        };
        if (updated.IsImap) updated = updated with { Path = StorageTarget.ImapAddress(updated.ImapHost, updated.ImapPort, updated.ImapUser, updated.ImapBaseFolder) };
        var result = WithStorages(s, s.Storages.Select(x => x.Id == t.Id ? updated : x).ToList(), requireValid: updated);
        // Switching a location off or to optional can take away the last confirmation deleting depends on.
        var warnings = result.Warnings.ToList();
        if (DeletingNeedsStorageButLost(s, result.Settings))
            throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Get("Cfg.StorageNeededForDelete"));
        if (PermanentDeleteLosesItsSecondCopy(s, result.Settings) is { } copies)
            throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Format("Cfg.PermanentNeedsTwo", copies));
        return result with { Warnings = warnings };
    }

    /// <summary>Removes a storage location from the settings (the files on it stay). Destructive: it no longer holds a copy.</summary>
    public static ConfigurationChange RemoveStorage(AppSettings s, string id)
    {
        var t = FindStorage(s, id);
        var rest = s.Storages.Where(x => x.Id != t.Id).ToList();
        var problems = StorageValidation.ValidateSet(rest);
        if (problems.Count > 0) throw new ConfigurationException(ConfigurationCodes.Blocked, string.Join(" ", problems));
        var result = s with { Storages = rest };
        if (DeletingNeedsStorageButLost(s, result)) throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Get("Cfg.StorageNeededForDelete"));
        if (PermanentDeleteLosesItsSecondCopy(s, result) is { } copies)
            throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Format("Cfg.PermanentNeedsTwo", copies));
        return new ConfigurationChange(result, [], true, Loc.Format("Cfg.RemoveStorageReason", t.DisplayName));
    }

    public static StorageTarget FindStorage(AppSettings s, string id) =>
        s.Storages.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Format("Cli.StorageUnknownId", id));

    private static bool DeletingNeedsStorageButLost(AppSettings before, AppSettings after) =>
        before.CanDeleteFromSources() && !after.CanDeleteFromSources() && after.Accounts.Any(a => a.Retention.DeleteFromSourceAfterArchive);

    /// <summary>
    /// Permanent deleting needs two required pack locations. Taking one away (optional, off, removed) while an account deletes for good
    /// would leave a single copy behind that permanent deleting relies on: the same rule as when turning it on.
    /// </summary>
    private static int? PermanentDeleteLosesItsSecondCopy(AppSettings before, AppSettings after)
    {
        var copiesBefore = before.RequiredStorages().Count(t => t.IsPackTarget);
        var copiesAfter = after.RequiredStorages().Count(t => t.IsPackTarget);
        var permanent = after.Accounts.Any(a => a.Retention.DeleteFromSourceAfterArchive && a.Retention.PermanentDelete);
        return permanent && copiesAfter < copiesBefore && copiesAfter < 2 ? copiesAfter : null;
    }

    // ------------------------------------------------------------------ schedule, language, integration

    /// <summary>"hourly", "daily" (with <paramref name="dailyAt"/> "HH:mm") or "manual".</summary>
    public static ConfigurationChange SetSchedule(AppSettings s, string mode, string? dailyAt = null)
    {
        var schedule = s.Schedule;
        switch ((mode ?? "").Trim().ToLowerInvariant())
        {
            case "hourly": schedule = schedule with { Mode = ScheduleMode.Hourly, Enabled = true }; break;
            case "manual": schedule = schedule with { Mode = ScheduleMode.Manual }; break;
            case "daily":
                schedule = schedule with { Mode = ScheduleMode.Daily, Enabled = true };
                if (!string.IsNullOrWhiteSpace(dailyAt))
                {
                    if (!TimeOnly.TryParseExact(dailyAt.Trim(), ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var time))
                        throw Invalid(Loc.Get("Cfg.TimeFormat"));
                    schedule = schedule with { DailyAt = time };
                }
                break;
            default: throw Invalid(Loc.Get("Cfg.ScheduleMode"));
        }
        return ConfigurationChange.Of(s with { Schedule = schedule });
    }

    public static ConfigurationChange SetLanguage(AppSettings s, string language)
    {
        var value = (language ?? "").Trim().ToLowerInvariant();
        if (value is not ("system" or "en" or "de")) throw Invalid(Loc.Get("Cfg.LanguageValue"));
        return ConfigurationChange.Of(s with { Ui = s.Ui with { Language = value } });
    }

    public static ConfigurationChange SetAutostart(AppSettings s, bool on) =>
        ConfigurationChange.Of(s with { Integration = s.Integration with { AutostartInTray = on } });

    /// <summary>Hotkey text like "Win+Shift+F": at least one modifier (Win, Ctrl, Alt, Shift) and exactly one key.</summary>
    public static ConfigurationChange SetHotkey(AppSettings s, string hotkey)
    {
        var normalized = NormalizeHotkey(hotkey) ?? throw Invalid(Loc.Get("Cfg.HotkeyFormat"));
        return ConfigurationChange.Of(s with { Integration = s.Integration with { QuickSearchHotkey = normalized, QuickSearchEnabled = true } });
    }

    public static string? NormalizeHotkey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var mods = new List<string>();
        string? key = null;
        foreach (var p in parts)
        {
            var m = p.ToLowerInvariant() switch { "win" => "Win", "ctrl" or "strg" => "Ctrl", "alt" => "Alt", "shift" => "Shift", _ => null };
            if (m is not null) { if (!mods.Contains(m)) mods.Add(m); }
            else if (key is null && p.Length is >= 1 and <= 12 && p.All(char.IsLetterOrDigit)) key = p.Length == 1 ? p.ToUpperInvariant() : p;
            else return null;
        }
        if (mods.Count == 0 || key is null) return null;
        var order = new[] { "Win", "Ctrl", "Alt", "Shift" };
        return string.Join('+', order.Where(mods.Contains).Append(key));
    }

    // ------------------------------------------------------------------ helpers

    private static ConfigurationChange WithAccounts(AppSettings s, IReadOnlyList<AccountSettings> accounts) =>
        ConfigurationChange.Of(s with { Accounts = accounts });

    private static ConfigurationChange WithStorages(AppSettings s, IReadOnlyList<StorageTarget> storages, StorageTarget requireValid)
    {
        var own = StorageValidation.Validate(requireValid);
        if (own.Count > 0) throw Invalid(string.Join(" ", own));
        var set = StorageValidation.ValidateSet(storages);
        if (set.Count > 0) throw Invalid(string.Join(" ", set));
        return ConfigurationChange.Of(s with { Storages = storages });
    }

    private static string NewAccountId(AppSettings s, string? requested, string basis)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var id = AccountIds.Slug(requested);
            if (s.Accounts.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                throw new ConfigurationException(ConfigurationCodes.Exists, Loc.Format("Cfg.AccountExists", id));
            return id;
        }
        return UniqueId(AccountIds.Slug(basis), s.Accounts.Select(a => a.Id));
    }

    private static string UniqueId(string slug, IEnumerable<string> taken)
    {
        var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        if (!set.Contains(slug)) return slug;
        for (var i = 2; ; i++)
            if (!set.Contains(slug + "-" + i)) return slug + "-" + i;
    }

    private static string? HostProblem(string host)
    {
        if (host.Length == 0) return Loc.Get("Storage.Invalid.NoHost");
        if (host.Contains("://", StringComparison.Ordinal) || host.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or '@')) return Loc.Get("Storage.Invalid.HostFormat");
        if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[')) return Loc.Get("Storage.Invalid.PortInHost");
        return null;
    }

    private static ConfigurationException Invalid(string message) => new(ConfigurationCodes.Invalid, message);
}
