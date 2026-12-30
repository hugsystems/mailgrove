using System.Runtime.CompilerServices;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>
/// Snapshot tests of the <c>--json</c> output (docs/cli.md, "JSON output"). A snapshot lists every property path of the output with its JSON type, not the
/// values, so it fails when a field is renamed, removed or changes its type, and stays quiet about dates, hashes and counts. A new field needs a
/// new snapshot (run with MAILGROVE_UPDATE_SNAPSHOTS=1, look at the diff, and document the field in docs/cli.md).
/// </summary>
[Collection("cli")]
public sealed class JsonSchemaTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    internal static string SnapshotDir([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "Snapshots");

    /// <summary>One line per property path and JSON type: "accounts[].id:string". Arrays are merged over their elements; an empty array says so.</summary>
    internal static string Skeleton(JsonElement root)
    {
        var lines = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(JsonElement e, string path)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var any = false;
                    foreach (var p in e.EnumerateObject()) { any = true; Walk(p.Value, path.Length == 0 ? p.Name : path + "." + p.Name); }
                    if (!any) lines.Add(path + ":empty-object");
                    break;
                case JsonValueKind.Array:
                    if (e.GetArrayLength() == 0) lines.Add(path + "[]:empty");
                    foreach (var item in e.EnumerateArray()) Walk(item, path + "[]");
                    break;
                case JsonValueKind.String: lines.Add(path + ":string"); break;
                case JsonValueKind.Number: lines.Add(path + ":number"); break;
                case JsonValueKind.True or JsonValueKind.False: lines.Add(path + ":boolean"); break;
                default: lines.Add(path + ":null"); break;
            }
        }
        Walk(root, "");
        return string.Join('\n', lines) + "\n";
    }

    private static string? Compare(string name, JsonElement actual)
    {
        var text = Skeleton(actual);
        var path = Path.Combine(SnapshotDir(), name + ".txt");
        if (Environment.GetEnvironmentVariable("MAILGROVE_UPDATE_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(SnapshotDir());
            File.WriteAllText(path, text);
            return null;
        }
        if (!File.Exists(path)) return $"{name}: snapshot is missing, it would be:\n{text}";
        var expected = File.ReadAllText(path).Replace("\r\n", "\n");
        return expected == text ? null : $"{name}: the JSON schema changed.\n--- expected\n{expected}--- actual\n{text}";
    }

    [Fact]
    public async Task The_json_output_of_every_reading_command_keeps_its_schema()
    {
        var share = Path.Combine(_h.Dir, "archive");
        var settings = new AppSettings
        {
            LocalDataDir = _h.Dir,
            Storages =
            [
                new StorageTarget { Id = "nas", DisplayName = "NAS", Kind = StorageKind.LocalFolder, Path = share, Required = true },
                new StorageTarget { Id = "kopie", DisplayName = "Copy", Kind = StorageKind.LocalFolder, Path = Path.Combine(_h.Dir, "copy"), Required = false },
            ],
            Accounts =
            [
                new AccountSettings { Id = "anna", DisplayName = "Anna", Kind = SourceKind.Imap, ImapHost = "127.0.0.1", ImapPort = 1, ImapSsl = false, CredentialTarget = "Mailgrove/anna" },
                new AccountSettings { Id = "alt", DisplayName = "Old", Kind = SourceKind.PstFile, PstFilePath = Path.Combine(_h.Dir, "old.pst") },
            ],
        };
        _h.Seed(settings);
        _h.Credentials.Write("Mailgrove/anna", "anna", "synthetic-test-password");
        Assert.Equal(SyntheticSource.Count, await SyntheticArchive.ArchiveAsync(settings, _h.Credentials));
        // A run against the unreachable server leaves one failed entry in the run history.
        await _h.RunAsync("run", "--json");

        var sha = (await _h.RunAsync("search", "Betreff", "--json")).Json().GetProperty("hits")[0].GetProperty("sha256").GetString()!;
        var extracted = Path.Combine(_h.Dir, "out.eml");
        var problems = new List<string>();

        async Task Check(string name, params string[] args)
        {
            var r = await _h.RunAsync(args.Append("--json").ToArray());
            var line = r.Out.Trim().Split('\n').LastOrDefault();
            if (string.IsNullOrWhiteSpace(line)) { problems.Add($"{name}: no JSON on stdout (exit {r.Exit}): {r.Err}"); return; }
            if (Compare(name, JsonDocument.Parse(line).RootElement) is { } p) problems.Add(p + $"(exit {r.Exit})");
        }

        await Check("version", "version");
        await Check("about", "about");
        await Check("account-list", "account", "list");
        await Check("account-show", "account", "show", "anna");
        await Check("storage-list", "storage", "list");
        await Check("storage-status", "storage", "status");
        await Check("schedule-show", "schedule", "show");
        await Check("retention-show", "retention", "show");
        await Check("config-show", "config", "show");
        await Check("config-validate", "config", "validate");
        await Check("status", "status");
        await Check("runs-list", "runs", "list");
        await Check("runs-show", "runs", "show");
        await Check("index-status", "index", "status");
        await Check("verify", "verify");
        await Check("search", "search", "Betreff");
        await Check("preview", "preview", sha);
        await Check("extract", "extract", sha, "--out", extracted);
        await Check("log-tail", "log", "tail");
        await Check("update-check", "update", "check");
        await Check("retention-set-dry-run", "retention", "set", "anna", "--archive-older-than", "5", "--dry-run");
        await Check("error-not-found", "account", "show", "does-not-exist");
        await Check("error-usage", "frobnicate");
        await Check("error-confirmation", "account", "remove", "anna");
        await Check("credential-test-failed", "credential", "test", "anna");

        Assert.True(File.Exists(extracted));
        Assert.True(problems.Count == 0, string.Join("\n\n", problems));
    }

    [Fact]
    public async Task The_json_output_of_the_import_queue_commands_keeps_its_schema()
    {
        var pst = Path.Combine(_h.Dir, "Old.pst");
        File.WriteAllText(pst, "x");
        _h.Seed(new AppSettings { LocalDataDir = _h.Dir });
        var problems = new List<string>();

        async Task Check(string name, params string[] args)
        {
            var r = await _h.RunAsync(args.Append("--json").ToArray());
            var line = r.Out.Trim().Split('\n').LastOrDefault();
            if (string.IsNullOrWhiteSpace(line)) { problems.Add($"{name}: no JSON on stdout (exit {r.Exit}): {r.Err}"); return; }
            if (Compare(name, JsonDocument.Parse(line).RootElement) is { } p) problems.Add(p + $"(exit {r.Exit})");
        }

        await Check("import-pst-queued", "import-pst", pst, "--address", "alex.meyer@example.com", "--queue", "--no-worker");
        var id = new SettingsService(_h.SettingsPath).Load().Imports[0].Id;
        var queue = new ImportQueueStore(_h.Dir);
        queue.MarkRunning(id);
        queue.ReportProgress(id, 40, 100);
        await Check("import-queue", "import", "queue");
        await Check("import-list", "import", "list");
        await Check("import-set", "import", "set", id, "--address", "alex.meyer@example.com", "--address", "a.meyer@example.org");
        await Check("import-pause", "import", "pause", id);
        await Check("import-resume", "import", "resume", id, "--no-worker");
        await Check("import-cancel", "import", "cancel", id);
        await Check("import-worker", "import", "worker");

        Assert.True(problems.Count == 0, string.Join("\n\n", problems));
    }

    [Fact]
    public void The_skeleton_notices_renamed_removed_and_retyped_fields()
    {
        string S(string json) => Skeleton(JsonDocument.Parse(json).RootElement);
        var baseline = S("""{"version":1,"items":[{"id":"a","n":1}],"note":null}""");
        Assert.NotEqual(baseline, S("""{"version":1,"items":[{"ident":"a","n":1}],"note":null}"""));
        Assert.NotEqual(baseline, S("""{"version":1,"items":[{"id":"a"}],"note":null}"""));
        Assert.NotEqual(baseline, S("""{"version":1,"items":[{"id":"a","n":"1"}],"note":null}"""));
        Assert.Equal(baseline, S("""{"version":2,"items":[{"id":"b","n":7},{"id":"c","n":8}],"note":null}"""));
        Assert.Contains("items[]:empty", S("""{"items":[]}"""));
    }
}
