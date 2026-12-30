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
        _emailAddress = AddressGroups.JoinList(source.AllAddresses);
    }

    public override string ToString() => DisplayName;

    public string Id => _source.Id;
    public string DisplayName => _source.DisplayName;
    public string PstFilePath => _source.PstFilePath;

    /// <summary>The address(es) the import belongs to ("a@x.com, b@x.com"); empty = "Other sources".</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AddressText), nameof(EmailProblem))] private string _emailAddress;

    public string AddressText => AddressGroups.ParseList(EmailAddress, out _) is { Count: > 0 } list ? AddressGroups.JoinList(list) : L10n.Get("Archive.OtherSourcesAddress");
    public string? EmailProblem => string.IsNullOrWhiteSpace(EmailAddress) || AddressGroups.ParseList(EmailAddress, out _) is not null ? null
        : L10n.Format("Account.BadAddress", AddressGroups.ParseList(EmailAddress, out var bad) is null ? bad : EmailAddress.Trim());
    public string Detail => PstFilePath;

    /// <summary>A bad address leaves the old addresses as they were (the problem is shown next to the field).</summary>
    public ImportEntry ToSettings()
    {
        var list = AddressGroups.ParseList(EmailAddress, out _);
        return list is null ? _source : _source with { EmailAddress = list.Count > 0 ? list[0] : null, ExtraAddresses = list.Skip(1).ToList() };
    }
}
