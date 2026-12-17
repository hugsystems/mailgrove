using Mailgrove.Agent.Cli;
using Mailgrove.Localization;
using Mailgrove.Updates;

namespace Mailgrove.Agent.Commands;

/// <summary>"update check": asks GitHub Releases whether a newer version exists. Only an installed copy (Setup.exe, MSI) can update itself.</summary>
public sealed class UpdateCheckCommand : CliCommand
{
    public override string Path => "update check";
    public override bool NeedsSettings => false;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var client = UpdateClientFactory.Create();
        if (!client.IsInstalled)
            return ctx.Emit(new { supported = false, currentVersion = VersionCommand.AppVersion, updateAvailable = false },
                o => o.WriteLine(Loc.Get("Cli2.UpdateNotSupported")));
        try
        {
            var offer = await client.CheckAsync(ctx.Ct);
            if (offer is null)
                return ctx.Emit(new { supported = true, currentVersion = client.CurrentVersion, updateAvailable = false },
                    o => o.WriteLine(Loc.Format("Cli2.UpdateUpToDate", client.CurrentVersion)));
            return ctx.Emit(
                new
                {
                    supported = true, currentVersion = offer.CurrentVersion, updateAvailable = true, latestVersion = offer.Version, critical = offer.Critical,
                    notes = offer.Notes.Select(n => new { version = n.Version, text = ReleaseNotes.ToPlainText(n.Markdown) }).ToArray(),
                },
                o =>
                {
                    o.WriteLine(Loc.Format("Cli2.UpdateAvailable", offer.Version, offer.CurrentVersion));
                    foreach (var n in offer.Notes) { o.WriteLine(); o.WriteLine(n.Version); o.WriteLine(ReleaseNotes.ToPlainText(n.Markdown)); }
                    o.WriteLine(); o.WriteLine(Loc.Get("Cli2.UpdateHowToApply"));
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ctx.Fail("update-check-failed", Loc.Format("Cli2.UpdateCheckFailed", ex.Message));
        }
    }
}
