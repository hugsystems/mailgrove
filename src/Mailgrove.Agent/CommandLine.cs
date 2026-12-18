using Mailgrove.Localization;
namespace Mailgrove.Agent;

public sealed record ParsedCommand(string Name, string? Positional, IReadOnlyDictionary<string, string?> Options, string? Error)
{
    public string? Option(string name) => Options.TryGetValue(name, out var v) ? v : null;
    public bool Flag(string name) => Options.ContainsKey(name);
}

/// <summary>Small hand-written parser: "&lt;command&gt; [positional] [--option value] [--flag]".</summary>
public static class CommandLine
{
    private sealed record Spec(string[] Valued, string[] Flags, bool PositionalRequired, bool PositionalAllowed, string[] Required);

    private static readonly Dictionary<string, Spec> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["run"] = new(["account"], ["scheduled", "dry-run-delete"], false, false, []),
        ["import-pst"] = new(["account", "address"], ["analyze", "json"], true, true, []),
        ["verify"] = new([], ["deep", "full", "sample", "dry-run", "estimate"], false, false, []),
        ["rebuild-index"] = new([], [], false, false, []),
        ["search"] = new(["limit", "account", "folder", "from", "to"], ["json"], true, true, []),
        ["extract"] = new(["out"], [], true, true, ["out"]),
        ["preview"] = new([], ["json", "text-only"], true, true, []),
        ["accounts"] = new([], ["json"], false, false, []),
        ["status"] = new([], [], false, false, []),
        ["test-storage"] = new(["id", "path", "size-mb"], [], false, false, []),
        ["sync"] = new(["storage"], ["dry-run"], false, false, []),
        ["help"] = new([], [], false, false, []),
    };

    public const string Usage = """
        Mailgrove.Agent <command> [options]

        Commands:
          run [--account <id>] [--scheduled] [--dry-run-delete]   Archive run (--dry-run-delete: rehearse the deleting only)
          import-pst <path> [--address <email>] [--analyze]       One-time PST import as an import entry (not an account);
                                                                  the same file again continues. --analyze: mails, size, folders, time.
          verify [--deep|--full] [--dry-run --estimate]           Check the archive; one line per storage location.
                                                                  --full --dry-run --estimate: read 1 % and say how long a full check takes
          rebuild-index                                           Rebuild the search index from the archive
          search [--json] [--limit <n>] [--account <id>] [--folder <path>] [--from <YYYY-MM-DD>] [--to <YYYY-MM-DD>] "<query>"
                                                                  Search the index. --json: one JSON object (schema 1) on stdout,
                                                                  for programs without the app (Outlook add-in); default 50, at most 1000 results.
          accounts --json                                         Accounts of the archive with message counts (JSON, schema 1)
          extract <sha256> --out <file>                           Write an archived message (.msg/.eml, unchanged) to a file;
                                                                  stdout: one JSON object with path and format. Exit 4 = archive not reachable.
          preview <sha256> --json [--text-only]                   Reading preview of an archived message (JSON, schema 1): header, text,
                                                                  sanitized HTML (no scripts, no remote content; omitted with
                                                                  --text-only), attachment list. Writes nothing.
          status                                                  Show the status, the copy state per location and the last runs
          sync [--storage <id>] [--dry-run]                       Copy missing archive files to storage locations (from one that has them),
                                                                  read them back, write the journal. Resumable; --dry-run only shows what is missing.
                                                                  Cancel as with a run; excludes archive runs and index rebuilds.
          test-storage [--id <id>] [--path <folder>] [--size-mb <n>]
                                                                  Test a storage location (reachability, permissions, latency, throughput;
                                                                  default 256 MB). Without --id: all active locations.

        Global options:
          --settings <path>        Use another settings.json
          --lang <system|en|de>    Language of the output (default: ui.language from settings.json, else the Windows language)
        """;

    public static ParsedCommand Parse(string[] args)
    {
        if (args.Length == 0) return Fail("", "No command given.");
        var name = args[0];
        if (name is "--help" or "-h" or "/?") name = "help";
        if (!Commands.TryGetValue(name, out var spec)) return Fail(name, $"Unknown command '{name}'.");
        name = name.ToLowerInvariant();

        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(arg);
                continue;
            }
            var key = arg[2..];
            if (key == "settings" || key == "lang" || spec.Valued.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) return Fail(name, $"Option --{key} needs a value.");
                options[key] = args[++i];
            }
            else if (spec.Flags.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                options[key] = null;
            }
            else
            {
                return Fail(name, $"Unknown option '--{key}' for '{name}'.");
            }
        }

        foreach (var required in spec.Required)
            if (!options.ContainsKey(required)) return Fail(name, $"Option --{required} is missing.");

        if (!spec.PositionalAllowed && positional.Count > 0) return Fail(name, $"Unexpected argument '{positional[0]}'.");
        if (spec.PositionalRequired && positional.Count == 0) return Fail(name, "Argument is missing.");
        // import-pst takes exactly one path; search joins loose words into one query.
        if (name is "import-pst" or "extract" or "preview" && positional.Count > 1) return Fail(name, $"Unexpected argument '{positional[1]}'.");

        return new ParsedCommand(name, positional.Count == 0 ? null : string.Join(' ', positional), options, null);
    }

    private static ParsedCommand Fail(string name, string error) =>
        new(name, null, new Dictionary<string, string?>(), error);
}
