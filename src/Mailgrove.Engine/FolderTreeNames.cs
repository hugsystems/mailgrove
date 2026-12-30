using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

/// <summary>The index only knows account ids; <see cref="FolderNode.AccountName"/> comes from <see cref="AccountSettings.DisplayName"/>.</summary>
public static class FolderTreeNames
{
    public static IReadOnlyList<FolderNode> Apply(IReadOnlyList<FolderNode> tree, AppSettings settings)
    {
        var names = settings.Accounts.ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);
        foreach (var i in settings.Imports) names.TryAdd(i.Id, ImportName(i));   // an import shows "PST import <file name>"
        return tree.Select(n => Rename(n, names)).ToList();
    }

    /// <summary>
    /// U6: how an import is named in the tree and in hit lists: "PST import archive-2019" (the file name without ".pst"). A name the user
    /// gave to the import is kept as it is, after the words "PST import".
    /// </summary>
    public static string ImportName(ImportEntry import)
    {
        var name = import.DisplayName.Trim();
        if (name.EndsWith(".pst", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return Loc.Format("Tree.ImportName", name.Length == 0 ? import.Id : name);
    }

    private static FolderNode Rename(FolderNode node, Dictionary<string, string> names) =>
        node with
        {
            AccountName = names.TryGetValue(node.AccountId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : node.AccountName,
            Children = node.Children.Select(c => Rename(c, names)).ToList(),
        };
}
