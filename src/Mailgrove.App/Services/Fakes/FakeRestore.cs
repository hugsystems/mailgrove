using Mailgrove.App.Helpers;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.App.ViewModels;

/// <summary>--demo-restore: "Restore an existing archive" with an archive that was found. Example data, no folder is read.</summary>
public sealed partial class RestoreViewModel
{
    internal void ShowDemo()
    {
        var nas = new StorageTarget { Id = "nas", DisplayName = L10n.Get("Demo.StorageNas"), Kind = StorageKind.SmbShare, Path = @"\\nas\archive\mailgrove" };
        var usb = new StorageTarget { Id = "usb", DisplayName = L10n.Get("Demo.StorageUsb"), Kind = StorageKind.LocalFolder, Path = @"E:\Mailgrove", Required = false };
        var imap = new AccountSettings { Id = "example-mail", DisplayName = "Example Mail", Kind = SourceKind.Imap, ImapHost = "imap.example.example", CredentialTarget = "Mailgrove/example-mail" };
        Path = nas.Path;
        Inspection = new ArchiveInspection
        {
            State = ArchiveInspectionState.Ok, Path = nas.Path, ArchiveId = "7c1e4b52-0000-4000-8000-3f9a1c2e5d70", MessageCount = 4812, JournalEvents = 4812,
            OldestMessage = new DateTimeOffset(2019, 3, 4, 9, 0, 0, TimeSpan.Zero), NewestMessage = new DateTimeOffset(2026, 12, 11, 16, 30, 0, TimeSpan.Zero),
            LastBackupAt = new DateTimeOffset(2026, 12, 12, 2, 14, 0, TimeSpan.Zero), HasConfigBackup = true,
            Accounts = [new("example-mail", "Example Mail", SourceKind.Imap, [], 3120, true), new("pst-2019", "archive-2019.pst", SourceKind.PstFile, [], 1692, true)],
        };
        Fill(new RestorePlan(new AppSettings(), true, [new PlannedAccount(imap, true, false, true)],
            [new StorageCheck(nas, StorageCheckState.Source, null), new StorageCheck(usb, StorageCheckState.NotReachable, null)], []));
        OnPropertyChanged(nameof(HasPasswords));
    }
}
