using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Writes settings.json (no secrets in it) to a file, or to the screen without --out.</summary>
public sealed class ConfigExportCommand : CliCommand
{
    public override string Path => "config export";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("out", "file")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var text = ConfigurationFile.Export(ctx.Settings);
        if (ctx.Opt("out") is not { } file)
            return Task.FromResult(ctx.Emit(new { settings = ConfigurationFile.ToNode(ctx.Settings) }, o => o.WriteLine(text)));
        var full = System.IO.Path.GetFullPath(file);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        // Written completely under a temp name, then moved into place (P1 provides a shared AtomicFile in Contracts; switch to it then).
        var tmp = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
        return Task.FromResult(ctx.Emit(new { path = full }, o => o.WriteLine(Loc.Format("Cli2.ConfigExported", full))));
    }
}
