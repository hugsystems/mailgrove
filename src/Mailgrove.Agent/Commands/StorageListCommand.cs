using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class StorageListCommand : CliCommand
{
    public override string Path => "storage list";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var credentials = ctx.Credentials;
        var storages = ctx.Settings.Storages.Select(t => CliViews.Storage(t, credentials)).ToList();
        return Task.FromResult(ctx.Emit(new { storages }, o =>
        {
            if (storages.Count == 0) { o.WriteLine(Loc.Get("Cli2.NoStorages")); return; }
            foreach (var t in storages)
                o.WriteLine($"{t.Id}  {t.DisplayName}  [{t.Kind}]  {t.Path}  " + (t.Required ? Loc.Get("Cli2.Required") : Loc.Get("Cli2.Optional")) +
                            (t.Enabled ? "" : "  " + Loc.Get("Cli2.Disabled")));
        }));
    }
}
