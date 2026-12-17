using Mailgrove.Localization;

namespace Mailgrove.Agent.Cli;

/// <summary>--help at every level: the list of all commands, the commands of one group, one command with its options.</summary>
public static class CliHelp
{
    public static void WriteTop(TextWriter w)
    {
        w.WriteLine(Loc.Get("Help.Title"));
        w.WriteLine();
        w.WriteLine(Loc.Get("Help.UsageLine"));
        w.WriteLine();
        w.WriteLine(Loc.Get("Help.Commands"));
        foreach (var c in CliRegistry.All.Where(c => !c.Hidden))
            w.WriteLine($"  {c.Path,-30} {Summary(c)}");
        w.WriteLine();
        w.WriteLine(Loc.Get("Help.GlobalOptions"));
        foreach (var o in CliArgs.Global) WriteOption(w, o);
        w.WriteLine();
        w.WriteLine(Loc.Get("Help.ExitCodes"));
        w.WriteLine(Loc.Get("Help.MoreHelp"));
    }

    public static void WriteGroup(TextWriter w, string group)
    {
        w.WriteLine(Loc.Format("Help.GroupTitle", group));
        w.WriteLine();
        foreach (var c in CliRegistry.All.Where(c => !c.Hidden && c.Path.StartsWith(group + " ", StringComparison.OrdinalIgnoreCase)))
            w.WriteLine($"  {c.Path,-30} {Summary(c)}");
        w.WriteLine();
        w.WriteLine(Loc.Format("Help.GroupMore", group));
    }

    public static void WriteCommand(TextWriter w, CliCommand c)
    {
        w.WriteLine(Summary(c));
        w.WriteLine();
        var options = c.Options.Count > 0 ? " [options]" : "";
        w.WriteLine(Loc.Get("Help.Usage") + $" mailgrove {c.Path}" + (c.PositionalHint.Length > 0 ? " " + c.PositionalHint : "") + options);
        if (c.Options.Count > 0)
        {
            w.WriteLine();
            w.WriteLine(Loc.Get("Help.Options"));
            foreach (var o in c.Options) WriteOption(w, o);
        }
        w.WriteLine();
        w.WriteLine(Loc.Get("Help.GlobalOptions"));
        foreach (var o in CliArgs.Global) WriteOption(w, o);
    }

    public static string Summary(CliCommand c)
    {
        var text = Loc.Get(c.HelpKey);
        return text.StartsWith('[') ? "" : text;
    }

    private static void WriteOption(TextWriter w, OptionSpec o)
    {
        var name = "--" + o.Name + (o.Valued ? " <" + o.ValueName + ">" : "");
        var key = "Help.Opt." + o.Name;
        var text = Loc.Get(key);
        w.WriteLine($"  {name,-32} {(text.StartsWith('[') ? "" : text)}");
    }
}
