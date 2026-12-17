using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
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
            id = i.Id, name = i.DisplayName, file = i.PstFilePath, address = i.EmailAddress,
            lastImportedAt = i.LastImportedAt,
        }).ToList();
        return Task.FromResult(ctx.Emit(new { imports }, o =>
        {
            if (imports.Count == 0) { o.WriteLine(Loc.Get("Cli2.NoImports")); return; }
            foreach (var i in imports) o.WriteLine($"{i.id}  {i.name}  {i.address ?? Loc.Get("Addr.OtherSources")}");
        }));
    }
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
            return Task.FromResult(ctx.Apply(change, new { removed = id }, o => o.WriteLine(Loc.Format("Cli2.ImportRemoved", id))));
        }
        catch (ConfigurationException ex) { return Task.FromResult(ctx.Fail(ex)); }
    }
}
