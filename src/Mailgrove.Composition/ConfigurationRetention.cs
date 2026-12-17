using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>A change of the retention settings; null = leave as it is.</summary>
public sealed record RetentionChange(int? ArchiveOlderThanDays = null, bool? DeleteFromSource = null, int? DeleteOlderThanDays = null, bool? PermanentDelete = null);

/// <summary>
/// The safety rules of "delete from the source after archiving", in one place for the CLI (the GUI follows the same rules):
/// deleting needs an account that can delete (not a one-time import, not an OST/Exchange store), at least one required pack location,
/// no pause after a restore; the wait is at least one day; permanent deleting needs at least two required locations. Turning
/// deleting or permanent deleting on is destructive and needs a confirmation.
/// </summary>
public static class ConfigurationRetention
{
    public const int MinDeleteDays = 1;

    /// <summary>
    /// "Deleting is paused after a restore" (RC1, <see cref="Mailgrove.Engine.DeletePause"/>): a reason text while the pause is active,
    /// otherwise null. A property so that tests can replace it.
    /// </summary>
    public static Func<AppSettings, string?> DeletePausedReason { get; set; } =
        s => Mailgrove.Engine.DeletePause.IsActive(s.LocalDataDir) ? Loc.Get("Cfg.DeletePaused") : null;

    /// <summary>Why this account cannot delete from its source, or null.</summary>
    public static string? DeleteBlockedReason(AccountSettings a) =>
        a.OneTimeImport ? Loc.Get("Cfg.OnceNoDelete")
        : a.Kind == SourceKind.OutlookStore && !(a.OutlookStoreFilePath?.EndsWith(".pst", StringComparison.OrdinalIgnoreCase) ?? false) ? OutlookDeleteHint.Text
        : null;

    /// <param name="accountIds">The accounts to change; empty = all accounts.</param>
    public static ConfigurationChange Apply(AppSettings s, IReadOnlyCollection<string> accountIds, RetentionChange change)
    {
        var targets = accountIds.Count == 0
            ? s.Accounts.ToList()
            : accountIds.Select(id => ConfigurationEdits.FindAccount(s, id)).ToList();
        if (targets.Count == 0) throw new ConfigurationException(ConfigurationCodes.NotFound, Loc.Get("Cfg.NoAccounts"));
        if (change.ArchiveOlderThanDays is < 0) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Get("Cfg.DaysNegative"));

        var warnings = new List<string>();
        var copies = s.RequiredStorages().Count(t => t.IsPackTarget);
        var turnsOnDelete = new List<string>();
        var turnsOnPermanent = new List<string>();
        var updated = new Dictionary<string, AccountSettings>(StringComparer.OrdinalIgnoreCase);

        var deleteDays = change.DeleteOlderThanDays;
        if (deleteDays is < MinDeleteDays)
        {
            warnings.Add(Loc.Format("Cfg.DeleteDaysClamped", MinDeleteDays));
            deleteDays = MinDeleteDays;
        }

        foreach (var a in targets)
        {
            var r = a.Retention;
            var deleteOn = change.DeleteFromSource ?? r.DeleteFromSourceAfterArchive;
            var permanent = change.PermanentDelete ?? r.PermanentDelete;

            if (change.DeleteFromSource == true || (change.PermanentDelete == true && deleteOn))
            {
                if (DeleteBlockedReason(a) is { } blocked)
                    throw new ConfigurationException(ConfigurationCodes.Blocked, $"{a.DisplayName}: {blocked}");
            }
            if (change.DeleteFromSource == true)
            {
                if (!s.CanDeleteFromSources()) throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Get("Cfg.DeleteNeedsStorage"));
                if (DeletePausedReason(s) is { } paused) throw new ConfigurationException(ConfigurationCodes.Blocked, paused);
                if (!r.DeleteFromSourceAfterArchive) turnsOnDelete.Add(a.DisplayName);
            }
            if (change.PermanentDelete == true && !r.PermanentDelete)
            {
                if (copies < 2) throw new ConfigurationException(ConfigurationCodes.Blocked, Loc.Format("Cfg.PermanentNeedsTwo", copies));
                turnsOnPermanent.Add(a.DisplayName);
            }

            updated[a.Id] = a with
            {
                Retention = r with
                {
                    ArchiveOlderThanDays = change.ArchiveOlderThanDays ?? r.ArchiveOlderThanDays,
                    DeleteFromSourceAfterArchive = deleteOn,
                    DeleteOlderThanDays = deleteDays ?? r.DeleteOlderThanDays,
                    PermanentDelete = permanent,
                },
            };
        }

        var result = s with { Accounts = s.Accounts.Select(a => updated.TryGetValue(a.Id, out var u) ? u : a).ToList() };
        if (turnsOnDelete.Count > 0 || turnsOnPermanent.Count > 0)
        {
            warnings.Add(Loc.Plural("Cfg.CopyCount", copies));
            if (copies < 2) warnings.Add(Loc.Get("Cfg.OnlyOneCopy"));
        }
        var reasons = new List<string>();
        if (turnsOnDelete.Count > 0) reasons.Add(Loc.Format("Cfg.ReasonDelete", string.Join(", ", turnsOnDelete)));
        if (turnsOnPermanent.Count > 0) reasons.Add(Loc.Format("Cfg.ReasonPermanent", string.Join(", ", turnsOnPermanent)));
        return new ConfigurationChange(result, warnings, reasons.Count > 0, reasons.Count > 0 ? string.Join(" ", reasons) : null);
    }
}
