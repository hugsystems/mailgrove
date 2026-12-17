using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>The index only knows account ids; <see cref="FolderNode.AccountName"/> comes from <see cref="AccountSettings.DisplayName"/>.</summary>
public static class FolderTreeNames
{
    public static IReadOnlyList<FolderNode> Apply(IReadOnlyList<FolderNode> tree, AppSettings settings)
    {
        var names = settings.Accounts.ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);
        foreach (var i in settings.Imports) names.TryAdd(i.Id, i.DisplayName);   // an import shows its PST file name
        return tree.Select(n => Rename(n, names)).ToList();
    }

    private static FolderNode Rename(FolderNode node, Dictionary<string, string> names) =>
        node with
        {
            AccountName = names.TryGetValue(node.AccountId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : node.AccountName,
            Children = node.Children.Select(c => Rename(c, names)).ToList(),
        };
}
