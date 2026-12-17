using CommunityToolkit.Mvvm.ComponentModel;
using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

/// <summary>One import (a PST file imported once) in the settings. It is no account: it has no retention and never runs by itself.</summary>
public sealed partial class ImportItem : ObservableObject
{
    private readonly ImportEntry _source;

    public ImportItem(ImportEntry source)
    {
        _source = source;
        _emailAddress = source.EmailAddress ?? "";
    }

    public override string ToString() => DisplayName;

    public string Id => _source.Id;
    public string DisplayName => _source.DisplayName;
    public string PstFilePath => _source.PstFilePath;

    /// <summary>The address the import belongs to; empty = "Other sources".</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AddressText), nameof(EmailProblem))] private string _emailAddress;

    public string AddressText => AddressGroups.Normalize(EmailAddress) ?? L10n.Get("Archive.OtherSourcesAddress");
    public string? EmailProblem => string.IsNullOrWhiteSpace(EmailAddress) || AddressGroups.Normalize(EmailAddress) is not null ? null : L10n.Format("Account.BadAddress", EmailAddress.Trim());
    public string Detail => PstFilePath;

    public ImportEntry ToSettings() => _source with
    {
        EmailAddress = AddressGroups.Normalize(EmailAddress) ?? (string.IsNullOrWhiteSpace(EmailAddress) ? null : _source.EmailAddress),
    };
}
