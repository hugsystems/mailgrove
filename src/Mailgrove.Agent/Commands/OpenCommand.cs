using System.Diagnostics;
using System.Text.Json;
using Mailgrove.Agent.Cli;
using Mailgrove.Localization;
using Mailgrove.Sources.Launcher;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// Opens an archived message in Outlook (.msg) or the default mail app (.eml): the message is written to %TEMP%\Mailgrove\open first.
/// The file is unencrypted mail content: it is removed at the next start of the app or agent after a day (see MailTempFiles).
/// </summary>
public sealed class OpenCommand : CliCommand
{
    public override string Path => "open";
    public override string PositionalHint => "<sha256>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("no-launch")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var sha = ctx.Positional(0).Trim().ToLowerInvariant();
        var dir = System.IO.Path.Combine(MailTempFiles.DefaultRoot, "open");
        Directory.CreateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, sha + ".bin");
        var cmd = new ParsedCommand("extract", sha, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["out"] = tmp }, null);
        using var buffer = new StringWriter();
        var exit = await JsonCommands.ExtractAsync(cmd, () => ctx.Root.CreateStore(ctx.Settings), () => ctx.Root.AnyStorageReachable(ctx.Settings), buffer, ctx.Ct);
        using var doc = JsonDocument.Parse(buffer.ToString());
        if (exit != 0)
            return ctx.Fail(doc.RootElement.GetProperty("error").GetProperty("code").GetString() ?? "failed", doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "", exit);

        var format = doc.RootElement.GetProperty("format").GetString();
        var path = System.IO.Path.Combine(dir, sha + (format == "msg" ? ".msg" : ".eml"));
        File.Move(tmp, path, overwrite: true);
        MailTempFiles.Shared.Track(path);
        if (!ctx.Flag("no-launch")) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return ctx.Emit(new { path, format, launched = !ctx.Flag("no-launch") }, o => o.WriteLine(Loc.Format(ctx.Flag("no-launch") ? "Cli2.OpenWritten" : "Cli2.OpenLaunched", path)));
    }
}
