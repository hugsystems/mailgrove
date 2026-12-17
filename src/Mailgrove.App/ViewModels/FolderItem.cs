using System.Collections.ObjectModel;
using Mailgrove.App.Helpers;
using Mailgrove.Contracts;

namespace Mailgrove.App.ViewModels;

/// <summary>Node in the account/folder tree. AccountId null = "All accounts".</summary>
public sealed class FolderItem
{
    public string Name { get; init; } = "";
    public string? AccountId { get; init; }
    public string FolderPath { get; init; } = "";
    /// <summary>Id of the account group this node belongs to (the root of a group and all its folders); null for a single account.</summary>
    public string? GroupId { get; init; }
    /// <summary>Accounts of the group (only on the root node of a group).</summary>
    public IReadOnlyList<string> MemberAccountIds { get; init; } = [];
    public bool IsGroup => GroupId is not null && FolderPath.Length == 0;
    /// <summary>"2 accounts" under the name of an account group (set by the view model, which knows the names).</summary>
    public string MembersText { get; set; } = "";
    public string CountText { get; set; } = "";
    public string Glyph { get; init; } = ""; // folder
    /// <summary>Accessible name of the tree node (screen reader, UI Automation).</summary>
    public override string ToString() => $"{Name} ({CountText})";

    public bool IsAccountRoot => AccountId is not null && FolderPath.Length == 0;
    public ObservableCollection<FolderItem> Children { get; } = [];

    public static FolderItem FromNode(FolderNode n, bool isRoot, string? groupId = null)
    {
        if (isRoot && n.MemberAccountIds is { Count: > 0 }) groupId = n.AccountId;
        var item = new FolderItem
        {
            Name = isRoot ? n.AccountName : n.FolderPath[(n.FolderPath.LastIndexOf('/') + 1)..],
            AccountId = n.AccountId,
            FolderPath = n.FolderPath,
            GroupId = groupId,
            MemberAccountIds = isRoot && groupId is not null ? n.MemberAccountIds ?? [] : [],
            CountText = Formatting.Count(n.MessageCount),
            Glyph = isRoot ? (groupId is not null ? "\uE902" : "") : "",
        };
        foreach (var c in n.Children) item.Children.Add(FromNode(c, false, groupId));
        return item;
    }
}
