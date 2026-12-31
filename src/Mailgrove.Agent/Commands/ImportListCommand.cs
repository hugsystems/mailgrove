using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Lists the one-time PST imports (import entries). They are no accounts and never run by themselves.</summary>
public sealed class ImportListCommand : CliCommand
{
    public override string Path => "import list";

    public override Task<int> RunAsync(CliContext ctx)
    {
        var imports = ctx.Settings.Imports.Select(i => new
        {
            id = i.Id, name = i.DisplayName, file = i.PstFilePath, address = i.EmailAddress, addresses = i.AllAddresses,
            lastImportedAt = i.LastImportedAt,
        }).ToList();
        return Task.FromResult(ctx.Emit(new { imports }, o =>
        {
            if (imports.Count == 0) { o.WriteLine(Loc.Get("Cli2.NoImports")); return; }
            foreach (var i in imports) o.WriteLine($"{i.id}  {i.name}  {(i.addresses.Count == 0 ? Loc.Get("Addr.OtherSources") : AddressGroups.JoinList(i.addresses))}{Missing(ctx, i.id)}");
        }));
    }

    /// <summary>For people only: emails that an earlier version may have skipped (docs/cli.md, "After the update"). The JSON output keeps its fields.</summary>
    private static string Missing(CliContext ctx, string id) =>
        SourceMap.ReadOpenRechecks(ctx.Settings.LocalDataDir, id) is > 0 and var open ? "  " + Loc.Plural("Cli2.ImportRecheck", open) : "";
}

/// <summary>Removes only the import entry. The archived emails stay and the PST file is never changed.</summary>
public sealed class ImportRemoveCommand : CliCommand
{
    public override string Path => "import remove";
    public override string PositionalHint => "<id>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        try
        {
            var change = ConfigurationEdits.RemoveImport(ctx.Settings, ctx.Positional(0));
            var id = ctx.Positional(0);
            var code = ctx.Apply(change, new { removed = id }, o => o.WriteLine(Loc.Format("Cli2.ImportRemoved", id)));
            // an import that is removed from the settings leaves the queue too (it would fail at its turn)
            if (code == ExitCodes.Ok && !ctx.Flag("dry-run")) new Mailgrove.Engine.ImportQueueStore(ctx.Settings.LocalDataDir).Remove(id);
            return Task.FromResult(code);
        }
        catch (ConfigurationException ex) { return Task.FromResult(ctx.Fail(ex)); }
    }
}
