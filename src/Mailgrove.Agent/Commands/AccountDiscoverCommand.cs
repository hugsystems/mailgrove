using Mailgrove.Agent.Cli;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Lists the accounts of the classic Outlook profile with the proposed way to archive each (read-only, no passwords). May start Outlook in the background.</summary>
public sealed class AccountDiscoverCommand : CliCommand
{
    public override string Path => "account discover";

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var found = await ctx.Root.CreateDiscovery().DiscoverAsync(ctx.Ct);
        var accounts = found.Select(d => new
        {
            email = d.EmailAddress,
            name = d.DisplayName,
            type = d.Type.ToString().ToLowerInvariant(),
            store = d.Store is null ? null : new { id = d.Store.StoreId, name = d.Store.DisplayName, type = d.Store.Type.ToString(), file = d.Store.FilePath },
            imap = d.Imap is null ? null : new { host = d.Imap.Host, port = d.Imap.Port, ssl = d.Imap.Ssl, user = d.Imap.User },
            suggestion = d.Suggestion is null ? null : new { kind = CliViews.KindName(d.Suggestion.Kind), text = d.Suggestion.Text, needsPassword = d.Suggestion.NeedsPassword, deleteSupported = d.Suggestion.DeleteSupported },
        }).ToList();
        return ctx.Emit(new { accounts }, o =>
        {
            if (accounts.Count == 0) { o.WriteLine(Loc.Get("Cli2.NoOutlookAccounts")); return; }
            foreach (var d in found) o.WriteLine($"{d.EmailAddress}  {d.DisplayName}  [{d.Type}]" + (d.Suggestion is null ? "" : "  → " + d.Suggestion.Text));
        });
    }
}
