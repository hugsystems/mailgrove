using Mailgrove.Agent.Cli;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>The last lines of the newest agent log (logs/agent-yyyyMMdd.log; English, no passwords are ever written to it).</summary>
public sealed class LogTailCommand : CliCommand
{
    public override string Path => "log tail";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("lines", "n")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (!int.TryParse(ctx.Opt("lines") ?? "50", out var lines) || lines is < 1 or > 10_000) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.LinesRange")));
        var dir = Path_(ctx);
        var file = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "agent-*.log").OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault() : null;
        var tail = file is null ? [] : ReadTail(file, lines);
        return Task.FromResult(ctx.Emit(new { file, lines = tail }, o =>
        {
            if (file is null) o.WriteLine(Loc.Get("Cli2.NoLog"));
            foreach (var l in tail) o.WriteLine(l);
        }));
    }

    private static string Path_(CliContext ctx) => System.IO.Path.Combine(ctx.Settings.LocalDataDir, "logs");

    private static List<string> ReadTail(string file, int count)
    {
        var queue = new Queue<string>();
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        while (reader.ReadLine() is { } line)
        {
            queue.Enqueue(line);
            if (queue.Count > count) queue.Dequeue();
        }
        return [.. queue];
    }
}
