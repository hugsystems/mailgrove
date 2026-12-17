using Mailgrove.Agent.Cli;
using Mailgrove.Localization;
using Mailgrove.Updates;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// "update apply": downloads the newer version and installs it when this program ends. Does nothing while an archive run is active
/// (the update would cut it off); run it again afterwards.
/// </summary>
public sealed class UpdateApplyCommand : CliCommand
{
    public override string Path => "update apply";
    public override bool NeedsSettings => false;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var client = UpdateClientFactory.Create();
        if (!client.IsInstalled) return ctx.Fail("not-supported", Loc.Get("Cli2.UpdateNotSupported"));
        try
        {
            var offer = await client.CheckAsync(ctx.Ct);
            if (offer is null)
                return ctx.Emit(new { updated = false, currentVersion = client.CurrentVersion }, o => o.WriteLine(Loc.Format("Cli2.UpdateUpToDate", client.CurrentVersion)));
            if (RunGuard.IsRunActive()) return ctx.Fail("run-active", Loc.Get("Cli2.UpdateRunActive"), ExitCodes.Partial);

            var last = -1;
            await client.DownloadAsync(offer, percent =>
            {
                if (ctx.Json || percent / 10 == last / 10) return;
                last = percent;
                ctx.Err.WriteLine(Loc.Format("Cli2.UpdateDownloading", percent));
            }, ctx.Ct);
            // The installer starts when this process has ended. The new version starts only if the app was running.
            client.ApplyAfterExit(offer, restart: false);
            return ctx.Emit(new { updated = true, currentVersion = offer.CurrentVersion, latestVersion = offer.Version },
                o => o.WriteLine(Loc.Format("Cli2.UpdateApplying", offer.Version)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ctx.Fail("update-failed", Loc.Format("Cli2.UpdateFailed", ex.Message));
        }
    }
}
