using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>About Mailgrove; --licenses prints the license and the third-party notices that ship next to the program.</summary>
public sealed class AboutCommand : CliCommand
{
    public override string Path => "about";
    public override bool NeedsSettings => false;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("licenses")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (!ctx.Flag("licenses"))
            return Task.FromResult(ctx.Emit(new { name = "Mailgrove", appVersion = VersionCommand.AppVersion, publisher = "HugSystems" },
                o => { o.WriteLine("Mailgrove " + VersionCommand.AppVersion); o.WriteLine(Loc.Get("Cli2.AboutText")); }));

        var files = new[] { "LICENSE", "LICENSE.txt", "LICENSE.md", "THIRD-PARTY-NOTICES.md" }
            .Select(n => System.IO.Path.Combine(AppContext.BaseDirectory, n)).Where(File.Exists).ToList();
        var texts = files.Select(f => new { file = System.IO.Path.GetFileName(f), text = File.ReadAllText(f) }).ToList();
        if (texts.Count == 0) return Task.FromResult(ctx.Fail("not-found", Loc.Get("Cli2.LicensesMissing")));
        return Task.FromResult(ctx.Emit(new { licenses = texts }, o =>
        {
            foreach (var t in texts) { o.WriteLine("== " + t.file + " =="); o.WriteLine(t.text); }
        }));
    }
}
