using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.Composition;

namespace Mailgrove.App.ViewModels;

/// <summary>
/// What the "Add storage location" dialog shows after a successful connection test: archive size, free space, estimated time,
/// what the target already holds, a warning if the space is short, and which of the buttons are allowed.
/// </summary>
public sealed partial class StorageAnalysisViewModel : ObservableObject
{
    public static string CopyNowText => L10n.Get("Analysis.CopyNow");
    public static string AddOnlyText => L10n.Get("Analysis.AddOnly");
    public static string AddText => L10n.Get("Analysis.Add");
    public static string ConfirmSpaceText => L10n.Get("Analysis.ConfirmSpace");

    public StorageAnalysisViewModel(StorageAnalysis analysis) => Analysis = analysis;

    public StorageAnalysis Analysis { get; }

    /// <summary>The target is an IMAP server: it receives mails, has no archive files and no readable free space.</summary>
    public bool IsImap => Analysis.Target.IsImap;

    public string ArchiveText => Analysis.ArchivePacks == 0 && Analysis.ArchiveMessages == 0 && Analysis.ArchiveBytes == 0
        ? L10n.Get("Analysis.StillEmpty")
        : IsImap ? $"{StorageTexts.Plural(Analysis.ArchiveMessages, "Unit.Mail")} · {Formatting.Bytes(Analysis.ArchiveBytes)}"
        : $"{StorageTexts.Plural(Analysis.ArchivePacks, "Unit.File")} · {StorageTexts.Plural(Analysis.ArchiveMessages, "Unit.Mail")} · {Formatting.Bytes(Analysis.ArchiveBytes)}";

    /// <summary>No row "Free space at the location" for an IMAP server.</summary>
    public bool ShowFreeSpace => !IsImap;

    public string FreeSpaceText => Analysis.FreeBytes is not { } free ? L10n.Get("Analysis.Unknown")
        : Analysis.TotalBytes is { } total ? L10n.Format("Storage.FreeOf", Formatting.Bytes(free), Formatting.Bytes(total)) : L10n.Format("Analysis.FreeOnly", Formatting.Bytes(free));

    public string DurationText
    {
        get
        {
            if (Analysis.EstimatedDuration is not { } d)
                return Analysis.MissingBytes == 0 && Analysis.WriteMegabytesPerSecond is not null ? L10n.Get("Analysis.NothingToCopy") : L10n.Get("Analysis.NoMeasurement");
            var time = d.TotalMinutes < 1 ? L10n.Get("Analysis.UnderMinute") : d.TotalMinutes < 90 ? L10n.Format("Analysis.AboutMinutes", Math.Round(d.TotalMinutes).ToString("0", Mailgrove.Localization.Loc.Culture)) : L10n.Format("Analysis.AboutHours", d.TotalHours.ToString("0.#", Formatting.Culture));
            var write = Analysis.WriteMegabytesPerSecond is { } w ? L10n.Format("Analysis.Write", w.ToString("0", Mailgrove.Localization.Loc.Culture)) : null;
            var read = Analysis.ReadMegabytesPerSecond is { } r ? L10n.Format("Analysis.Read", r.ToString("0", Mailgrove.Localization.Loc.Culture)) : null;
            var rates = string.Join(", ", new[] { write, read }.Where(x => x is not null));
            return rates.Length == 0 ? time : $"{time} ({rates})";
        }
    }

    public string StateText => Analysis.Message ?? "";

    /// <summary>"3 archive files · 120 messages · 90.0 MB still missing" (a target that holds part of the archive already).</summary>
    public string MissingText => IsImap
        ? L10n.Format("Analysis.MissingImap", StorageTexts.Plural(Analysis.MissingMessages, "Unit.Mail"), Formatting.Bytes(Analysis.MissingBytes))
        : L10n.Format("Analysis.Missing", StorageTexts.Plural(Analysis.MissingPacks, "Unit.File"), StorageTexts.Plural(Analysis.MissingMessages, "Unit.Mail"), Formatting.Bytes(Analysis.MissingBytes));

    public bool ShowMissing => Analysis.State == NewTargetState.ExistingArchive && (Analysis.MissingPacks > 0 || (IsImap && Analysis.MissingMessages > 0));

    public string? SuggestedPath => Analysis.SuggestedPath;
    public bool HasSpaceWarning => Analysis.SpaceWarning is { Length: > 0 };
    public string? SpaceWarning => Analysis.SpaceWarning;

    /// <summary>Unreachable or foreign archive: the target is not added at all.</summary>
    public bool IsRefused => !Analysis.CanAdd;

    public bool NeedsConfirmation => Analysis.RequiresConfirmationToAdd;

    /// <summary>Something would be copied (even if the space does not allow it).</summary>
    private bool WantsCopy => Analysis.MissingPacks > 0 || (IsImap && Analysis.MissingMessages > 0);

    public string PrimaryText => WantsCopy ? CopyNowText : AddText;
    public bool PrimaryEnabled => WantsCopy ? Analysis.CanCopy : Analysis.CanAdd;

    public string SecondaryText => AddOnlyText;
    public bool ShowSecondary => WantsCopy && Analysis.CanAdd;
    public bool SecondaryEnabled => ShowSecondary && (!NeedsConfirmation || ConfirmedAddWithoutSpace);

    /// <summary>The user explicitly accepted to add a target although the space is short (copying stays blocked).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecondaryEnabled))]
    private bool _confirmedAddWithoutSpace;
}
