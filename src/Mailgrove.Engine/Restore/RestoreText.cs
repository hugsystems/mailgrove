using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

/// <summary>Plain-language description of an inspection and a restore plan: the text of <c>restore --dry-run</c> and of the summary in the wizard.</summary>
public static class RestoreText
{
    public static string KindName(SourceKind kind) => kind switch
    {
        SourceKind.Imap => "IMAP",
        SourceKind.OutlookStore => "Outlook",
        _ => "PST",
    };

    public static string Summary(ArchiveInspection i)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Loc.Format("Restore.Text.Archive", i.Path, i.ArchiveId ?? "-"));
        var range = i.OldestMessage is { } from && i.NewestMessage is { } to ? " " + Loc.Format("Restore.Text.Range", from, to) : "";
        sb.AppendLine(Loc.Plural("Unit.Mail", i.MessageCount) + range);
        sb.AppendLine(i.LastBackupAt is { } at ? Loc.Format("Restore.Text.LastBackup", at.ToLocalTime()) : Loc.Get("Restore.Text.NoBackup"));
        return sb.ToString().TrimEnd();
    }

    public static string Describe(RestoreResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine(result.Message);
        if (result.Inspection is { State: ArchiveInspectionState.Ok } i) sb.AppendLine(Summary(i));
        if (result.Plan is not { } plan) return sb.ToString().TrimEnd();

        sb.AppendLine();
        sb.AppendLine(Loc.Get("Restore.Text.Accounts"));
        if (plan.Accounts.Count == 0) sb.AppendLine("  " + Loc.Get("Restore.Text.NoAccounts"));
        foreach (var a in plan.Accounts)
        {
            var notes = new List<string>();
            if (a.NeedsServerData) notes.Add(Loc.Get("Restore.Text.NeedsServerData"));
            if (a.NeedsPassword) notes.Add(Loc.Get("Restore.Text.NeedsPassword"));
            var seen = result.Inspection?.Accounts.FirstOrDefault(x => x.Id == a.Account.Id);
            sb.AppendLine("  " + Loc.Format("Restore.Text.Account", a.Account.DisplayName, KindName(a.Account.Kind),
                Loc.Plural("Unit.Mail", seen?.Messages ?? 0), notes.Count == 0 ? Loc.Get("Restore.Text.Ready") : string.Join(", ", notes)));
        }

        sb.AppendLine(Loc.Get("Restore.Text.Storages"));
        foreach (var c in plan.Storages)
            sb.AppendLine("  " + Loc.Format("Restore.Text.Storage", c.Target.DisplayName, c.Target.Path, StateText(c)));

        sb.AppendLine();
        sb.AppendLine(Loc.Get("Restore.Text.DeletePaused"));
        if (plan.PasswordsNeeded.Count > 0)
            sb.AppendLine(Loc.Format("Restore.Text.Passwords", string.Join(", ", plan.PasswordsNeeded)));
        return sb.ToString().TrimEnd();
    }

    public static string StateText(StorageCheck c) => c.State switch
    {
        StorageCheckState.Source => Loc.Get("Restore.State.Source"),
        StorageCheckState.Ok => Loc.Get("Restore.State.Ok"),
        StorageCheckState.WillBeCreated => Loc.Get("Restore.State.WillBeCreated"),
        StorageCheckState.NotReachable => Loc.Get("Restore.State.NotReachable") + (string.IsNullOrWhiteSpace(c.Message) ? "" : ": " + c.Message),
        StorageCheckState.ForeignArchive => Loc.Get("Restore.State.Foreign"),
        _ => Loc.Get("Restore.State.NeedsPassword"),
    };
}
