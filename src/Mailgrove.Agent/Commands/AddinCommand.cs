using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// The Outlook add-in (per user, no admin rights). status shows what is registered; enable/register add it (with the link protocol when the app
/// is next to the agent); disable/unregister remove it. Outlook must be restarted to load or drop the add-in. Outlook itself is not started.
/// </summary>
public sealed class AddinCommand(string verb) : CliCommand
{
    public override string Path => "addin " + verb;
    public override bool NeedsSettings => false;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var platform = ctx.Platform;
        if (!platform.AddinToolAvailable) return ctx.Fail("not-found", Loc.Get("Cli2.AddinToolMissing"));
        var args = verb switch
        {
            "status" => new List<string> { "status" },
            "enable" or "register" => Install(platform),
            _ => ["uninstall", .. (verb == "unregister" ? new[] { "--with-protocol" } : [])],
        };
        var (exit, output) = await platform.RunAddinToolAsync(args, ctx.Ct);
        if (exit < 0) return ctx.Fail("not-found", Loc.Get("Cli2.AddinToolMissing"));
        return ctx.Emit(new { ok = exit == 0, output }, o => (exit == 0 ? o : ctx.Err).WriteLine(output), exit == 0 ? ExitCodes.Ok : ExitCodes.Error);
    }

    private static List<string> Install(ICliPlatform platform)
    {
        var args = new List<string> { "install", "--dll", platform.AddinDllPath };
        if (platform.AppExePath is { } app) { args.Add("--app"); args.Add(app); }
        return args;
    }
}
