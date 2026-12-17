using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Mailgrove.Agent.Cli;
using Mailgrove.Composition;

namespace Mailgrove.Cli.Tests;

/// <summary>
/// The parity guard (CL1): what the GUI can do must be possible from the command line. The table "GUI action → CLI command"
/// is <see cref="ParityMap"/>; docs/cli.md holds the same table. A new <c>[RelayCommand]</c> in a ViewModel fails here until it has a row.
/// </summary>
public sealed partial class ParityTests
{
    private static string RepoRoot([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    private static string Normalize(string s) => s.Replace("Command", "", StringComparison.Ordinal).Replace(" ", "").ToLowerInvariant();

    [GeneratedRegex(@"\[RelayCommand[^\]]*\]\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|internal|protected)\s+)?(?:async\s+)?[\w<>\[\],.? ]+?\s+(\w+)\s*\(")]
    private static partial Regex RelayCommandMethod();

    [GeneratedRegex(@"\b(?:I?(?:Async)?RelayCommand(?:<[^>]+>)?|ICommand)\s+(\w+)\s*(?:\{|=>|=|;)")]
    private static partial Regex CommandProperty();

    /// <summary>Names of all commands of the ViewModels, the way the generated properties are called (without "Async" and "Command").</summary>
    private static SortedSet<string> GuiCommands()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var dir = Path.Combine(RepoRoot(), "src", "Mailgrove.App", "ViewModels");
        Assert.True(Directory.Exists(dir), "ViewModels folder not found: " + dir);
        foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in RelayCommandMethod().Matches(text)) names.Add(Trim(m.Groups[1].Value));
            foreach (Match m in CommandProperty().Matches(text)) names.Add(Trim(m.Groups[1].Value));
        }
        return names;

        static string Trim(string n) => (n.EndsWith("Async", StringComparison.Ordinal) ? n[..^5] : n).Replace("Command", "", StringComparison.Ordinal);
    }

    [Fact]
    public void The_scan_finds_the_commands_of_the_view_models()
    {
        // Guards the guard: if the scan found nothing (renamed folder, changed attribute), the next test would pass without checking anything.
        var found = GuiCommands();
        Assert.True(found.Count >= 9, "found only: " + string.Join(", ", found));
        Assert.Contains("StartRun", found);
        Assert.Contains("VerifyArchive", found);
        Assert.Contains("RebuildIndex", found);
    }

    [Fact]
    public void Every_command_of_a_view_model_has_a_row_in_the_parity_table()
    {
        var known = ParityMap.Entries.Select(e => Normalize(e.GuiAction)).ToHashSet();
        var missing = GuiCommands().Where(c => !known.Contains(Normalize(c))).ToList();
        Assert.True(missing.Count == 0, "GUI commands without a row in ParityMap and docs/cli.md: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_cli_command_of_the_table_exists()
    {
        foreach (var entry in ParityMap.Entries)
        {
            if (!entry.Cli.StartsWith("mailgrove ", StringComparison.Ordinal)) continue;   // "Ctrl+C" and similar
            foreach (var path in CliPaths(entry.Cli))
                Assert.True(CliRegistry.Resolve(path) is not null || CliRegistry.GroupOf(path) == string.Join(' ', path),
                    $"'{entry.Cli}' ({entry.GuiAction}): no command '{string.Join(' ', path)}'");
        }
    }

    [Fact]
    public void Every_visible_cli_command_is_named_in_the_table()
    {
        var covered = ParityMap.Entries.Where(e => e.Cli.StartsWith("mailgrove ", StringComparison.Ordinal)).SelectMany(e => CliPaths(e.Cli)).ToList();
        var missing = CliRegistry.All.Where(c => !c.Hidden && c.Path != "version")
            .Where(c => !covered.Any(p => c.Segments.Length >= p.Length && p.SequenceEqual(c.Segments.Take(p.Length), StringComparer.OrdinalIgnoreCase)))
            .Select(c => "mailgrove " + c.Path).ToList();
        Assert.True(missing.Count == 0, "commands without a row in the parity table: " + string.Join(", ", missing));
    }

    [Fact]
    public void The_table_in_docs_cli_md_is_the_parity_map()
    {
        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "cli.md")).Replace("\r\n", "\n");
        var start = doc.IndexOf("<!-- parity-table:start -->", StringComparison.Ordinal);
        var end = doc.IndexOf("<!-- parity-table:end -->", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "docs/cli.md has no parity table markers");

        // A pipe inside a cell is written \| in the markdown.
        static string Cell(string c) => c.Trim().Trim('`').Trim().Replace("\\|", "|");
        var rows = doc[start..end].Split('\n')
            .Where(l => l.StartsWith('|') && !l.StartsWith("| GUI action") && !l.StartsWith("|---") && !l.StartsWith("| ---"))
            .Select(l => Regex.Split(l.Trim().TrimStart('|').TrimEnd('|'), @"(?<!\\)\|").Select(Cell).ToArray())
            .Select(c => (Action: c[0], Cli: c[1], Note: c[2]))
            .ToList();
        var expected = ParityMap.Entries.Select(e => (Action: e.GuiAction, Cli: e.Cli, Note: e.Note)).ToList();
        Assert.Equal(expected, rows);
    }

    /// <summary>"mailgrove account add pst --once / mailgrove import-pst" → [account add pst], [import-pst]; "config show|get|set" → three paths; words after the path are not part of it.</summary>
    private static List<string[]> CliPaths(string cell)
    {
        var result = new List<string[]>();
        foreach (var part in cell.Split(" / "))
        {
            var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)   // "mailgrove"
                .TakeWhile(w => !w.StartsWith('-') && !w.StartsWith('<') && !w.StartsWith('[')).ToList();
            var alternatives = words.Count == 0 ? [""] : words[^1].Split('|');
            foreach (var last in alternatives) result.Add([.. words.Take(Math.Max(words.Count - 1, 0)), last]);
        }
        return result;
    }
}
