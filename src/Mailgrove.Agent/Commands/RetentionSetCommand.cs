using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// The same rules as the settings page: at least 1 day, deleting only with a required storage location, permanent deleting only with two,
/// no deleting while paused after a restore. Turning deleting on needs --yes; --dry-run shows the result without saving.
/// </summary>
public sealed class RetentionSetCommand : CliCommand
{
    public override string Path => "retention set";
    public override string PositionalHint => "[<account-id>...]";
    public override int MaxPositionals => 50;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("archive-older-than", "days"), new("delete"), new("no-delete"), new("delete-older-than", "days"), new("permanent"), new("no-permanent"), new("dry-run"),
    ];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (ctx.Flag("delete") && ctx.Flag("no-delete")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.DeleteConflict")));
        if (ctx.Flag("permanent") && ctx.Flag("no-permanent")) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.PermanentConflict")));
        if (!Days(ctx, "archive-older-than", out var archive) || !Days(ctx, "delete-older-than", out var deleteDays))
            return Task.FromResult(ctx.Usage(Loc.Get("Cli2.DaysExpected")));
        var change = new RetentionChange(archive, ctx.Flag("delete") ? true : ctx.Flag("no-delete") ? false : null, deleteDays,
            ctx.Flag("permanent") ? true : ctx.Flag("no-permanent") ? false : null);
        var result = ConfigurationRetention.Apply(ctx.Settings, ctx.Invocation.Positionals, change);
        var ids = ctx.Invocation.Positionals.Count > 0 ? ctx.Invocation.Positionals : ctx.Settings.Accounts.Select(a => a.Id).ToList();
        var items = ids.Select(id => ConfigurationEdits.FindAccount(result.Settings, id)).Select(a => new { id = a.Id, retention = CliViews.Retention(a) }).ToList();
        return Task.FromResult(ctx.Apply(result, new { accounts = items }, o =>
        {
            foreach (var i in items)
                o.WriteLine($"{i.id}: " + Loc.Format("Cli2.RetentionLine", i.retention.ArchiveOlderThanDays, CliViews.YesNo(i.retention.DeleteFromSource), i.retention.DeleteOlderThanDays, CliViews.YesNo(i.retention.PermanentDelete)));
        }));
    }

    private static bool Days(CliContext ctx, string name, out int? value)
    {
        value = null;
        if (ctx.Opt(name) is not { } text) return true;
        if (!int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n)) return false;
        value = n;
        return true;
    }
}
