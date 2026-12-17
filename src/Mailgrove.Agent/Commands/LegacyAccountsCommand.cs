using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>"accounts --json": the accounts of the archive with message counts (what the Outlook add-in asks for). "account list" shows the configuration instead.</summary>
public sealed class LegacyAccountsCommand : CliCommand
{
    public override string Path => "accounts";
    public override bool Hidden => true;

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (!ctx.Json) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.NeedsJson", "accounts")));
        return JsonCommands.AccountsAsync(() => ctx.Root.CreateIndex(ctx.Settings), tree => Mailgrove.Engine.FolderTreeNames.Apply(tree, ctx.Settings),
            AgentProgram.IndexProblem(ctx.Settings), ctx.Out, ctx.Ct, ctx.Settings);
    }
}
