using System.Text.Json;
using Mailgrove.Agent.Cli;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Reading preview of an archived message (header, text, sanitized HTML, attachment list). Writes nothing.</summary>
public sealed class PreviewCliCommand : CliCommand
{
    public override string Path => "preview";
    public override string PositionalHint => "<sha256>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("text-only")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var cmd = ctx.Invocation.ToParsed("preview");
        var root = ctx.Root;
        ISearchIndex OpenIndex() => root.CreateIndex(ctx.Settings);
        if (ctx.Json)
            return await JsonCommands.PreviewAsync(cmd, () => root.CreateStore(ctx.Settings), root.CreateParser, () => root.AnyStorageReachable(ctx.Settings), ctx.Out, ctx.Ct, OpenIndex);

        using var buffer = new StringWriter();
        var exit = await JsonCommands.PreviewAsync(cmd with { Options = new Dictionary<string, string?>(cmd.Options, StringComparer.OrdinalIgnoreCase) { ["text-only"] = null } },
            () => root.CreateStore(ctx.Settings), root.CreateParser, () => root.AnyStorageReachable(ctx.Settings), buffer, ctx.Ct, OpenIndex);
        using var doc = JsonDocument.Parse(buffer.ToString());
        var json = doc.RootElement;
        if (exit != 0)
        {
            ctx.Err.WriteLine(Loc.Format("Cli.Error", json.GetProperty("error").GetProperty("message").GetString()));
            return exit;
        }
        string Get(string name) => json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewFrom")}: {Get("from")}");
        ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewTo")}: {Get("to")}");
        ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewDate")}: {Get("date")}");
        ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewSubject")}: {Get("subject")}");
        if (json.TryGetProperty("marks", out var m) && m.ValueKind == JsonValueKind.Object && MailMarks.FromJson(m.GetRawText()) is { } marks)
        {
            if (MarksText.Flag(marks) is { Length: > 0 } flag) ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewFlag")}: {flag}");
            if (marks.Categories.Count > 0) ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewCategories")}: {string.Join(", ", marks.Categories)}");
        }
        foreach (var a in json.GetProperty("attachments").EnumerateArray()) ctx.Out.WriteLine($"{Loc.Get("Cli2.PreviewAttachment")}: {a.GetProperty("name").GetString()} ({a.GetProperty("size").GetInt64()} B)");
        ctx.Out.WriteLine();
        ctx.Out.WriteLine(Get("text"));
        return 0;
    }
}
