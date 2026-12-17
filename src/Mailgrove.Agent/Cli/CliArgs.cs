using Mailgrove.Localization;

namespace Mailgrove.Agent.Cli;

/// <summary>One option of a command. <paramref name="ValueName"/> null = a flag without value.</summary>
public sealed record OptionSpec(string Name, string? ValueName = null, bool Repeatable = false)
{
    public bool Valued => ValueName is not null;
}

/// <summary>The parsed command line: the command path, positional arguments and options.</summary>
public sealed class CliInvocation
{
    public required string[] Path { get; init; }
    public List<string> Positionals { get; } = [];
    public Dictionary<string, List<string>> Options { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Has(string name) => Options.ContainsKey(name);
    public string? Get(string name) => Options.TryGetValue(name, out var v) && v.Count > 0 ? v[^1] : null;
    public IReadOnlyList<string> GetAll(string name) => Options.TryGetValue(name, out var v) ? v : [];
    public bool Json => Has("json");
    public bool Yes => Has("yes");
    public bool Help => Has("help");

    /// <summary>The old flat parser type, for the commands that still use the shared implementations in <see cref="JsonCommands"/> and the sync code.</summary>
    public ParsedCommand ToParsed(string name) => new(name, Positionals.Count == 0 ? null : string.Join(' ', Positionals),
        Options.ToDictionary(o => o.Key, o => o.Value.Count == 0 ? null : (string?)o.Value[^1], StringComparer.OrdinalIgnoreCase), null);
}

/// <summary>
/// Parser of the grammar <c>mailgrove &lt;noun&gt; &lt;verb&gt; [arguments] [--option value] [--flag]</c>. Options may stand anywhere after the command path;
/// <c>--name=value</c> works too; <c>--</c> ends the options. There is no option that takes a password as its value: a password comes from
/// standard input or from a named environment variable (see <see cref="CliContext.ReadSecret"/>).
/// </summary>
public static class CliArgs
{
    /// <summary>Options every command accepts.</summary>
    public static readonly OptionSpec[] Global =
    [
        new("json"), new("yes"), new("help"), new("settings", "path"), new("lang", "system|en|de"),
    ];

    /// <summary>Returns the invocation or an error text (localized, never contains a value the user typed after an option).</summary>
    public static (CliInvocation? Invocation, string? Error) Parse(CliCommand command, IReadOnlyList<string> tokens)
    {
        var inv = new CliInvocation { Path = command.Segments };
        var specs = Global.Concat(command.Options).ToDictionary(o => o.Name, StringComparer.OrdinalIgnoreCase);
        var optionsEnded = false;
        for (var i = command.Segments.Length; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (optionsEnded || !token.StartsWith('-') || token.Length == 1 || (token.Length > 1 && char.IsDigit(token[1])))
            {
                inv.Positionals.Add(token);
                continue;
            }
            if (token == "--") { optionsEnded = true; continue; }
            string key;
            string? inline = null;
            if (token is "-h" or "-?") key = "help";
            else if (token == "-y") key = "yes";
            else if (token.StartsWith("--", StringComparison.Ordinal))
            {
                key = token[2..];
                var eq = key.IndexOf('=');
                if (eq >= 0) { inline = key[(eq + 1)..]; key = key[..eq]; }
            }
            else return (null, Loc.Format("Cli2.UnknownOption", "-" + SafeName(token)));

            if (!specs.TryGetValue(key, out var spec)) return (null, Loc.Format("Cli2.UnknownOption", "--" + SafeName(key)));
            if (!inv.Options.TryGetValue(spec.Name, out var list)) inv.Options[spec.Name] = list = [];
            if (spec.Valued)
            {
                if (inline is null)
                {
                    if (i + 1 >= tokens.Count) return (null, Loc.Format("Cli2.OptionNeedsValue", "--" + spec.Name));
                    inline = tokens[++i];
                }
                if (list.Count > 0 && !spec.Repeatable) return (null, Loc.Format("Cli2.OptionTwice", "--" + spec.Name));
                list.Add(inline);
            }
            else if (inline is not null) return (null, Loc.Format("Cli2.FlagTakesNoValue", "--" + spec.Name));
        }

        if (inv.Help) return (inv, null);
        if (inv.Positionals.Count < command.MinPositionals) return (null, Loc.Format("Cli2.ArgumentMissing", command.PositionalHint));
        if (inv.Positionals.Count > command.MaxPositionals) return (null, Loc.Format("Cli2.UnexpectedArgument", Trim(inv.Positionals[command.MaxPositionals])));
        return (inv, null);
    }

    /// <summary>An option name from the command line without anything after '=' (it could be a secret typed by mistake).</summary>
    private static string SafeName(string text)
    {
        var t = text.TrimStart('-');
        var eq = t.IndexOf('=');
        return Trim(eq >= 0 ? t[..eq] : t);
    }

    private static string Trim(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
