using Mailgrove.Agent.Cli;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>One run with all errors. 1 = the latest run.</summary>
public sealed class RunsShowCommand : CliCommand
{
    public override string Path => "runs show";
    public override string PositionalHint => "[<n>]";
    public override int MaxPositionals => 1;

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var n = 1;
        if (ctx.Invocation.Positionals.Count == 1 && (!int.TryParse(ctx.Positional(0), out n) || n < 1)) return ctx.Usage(Loc.Get("Cli2.RunNumber"));
        var runs = (await new RunHistory(ctx.Settings.LocalDataDir).ReadLastAsync(n, ctx.Ct)).Reverse().ToList();
        if (runs.Count < n) return ctx.Fail("not-found", Loc.Get("Cli.NoRun"));
        var run = runs[n - 1];
        return ctx.Emit(new { run = RunsListCommand.RunView(run) }, o =>
        {
            o.WriteLine(RunsListCommand.RunLine(run));
            foreach (var e in run.Errors) o.WriteLine("  " + Loc.Format("Cli.Error", e));
        });
    }
}
