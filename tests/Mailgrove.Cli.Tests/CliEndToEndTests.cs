using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Cli.Tests;

/// <summary>
/// The whole way through the command line only (CL1): setup → account add → credential set (stdin) → account test → run → search → retention set --yes → run → verify,
/// against a real IMAP server (GreenMail in its own Docker container) and a temp folder as the archive. Real IMAP source, pack store, SQLite index and parser;
/// only the Windows Credential Manager and the Task Scheduler are replaced by fakes, so nothing is written to the machine.
/// </summary>
[Collection("cli")]
public sealed class CliEndToEndTests : IDisposable
{
    private const int Mails = 6;
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    [DockerFact]
    public async Task A_whole_setup_and_two_runs_work_with_the_command_line_alone()
    {
        using var gm = await GreenMail.StartAsync();
        await gm.SeedAsync(Mails);
        var secret = gm.Password;
        var outputs = new List<string>();
        async Task<CliResult> Run(string[]? args, string? stdin = null)
        {
            var r = await _h.RunAsync(args!, stdin);
            outputs.Add(r.All);
            return r;
        }

        // ---- set up
        var share = Path.Combine(_h.Dir, "share");
        var setup = await Run(["setup", "--storage", share, "--schedule", "manual", "--accept-defaults", "--json"]);
        Assert.Equal(0, setup.Exit);
        Assert.Equal(0, (await Run(["account", "add", "imap", "--host", "127.0.0.1", "--port", gm.ImapPort.ToString(), "--no-ssl", "--id", "gm", "--name", "GreenMail",
            "--email", "cli-e2e@localhost", "--user", GreenMail.User, "--json"])).Exit);
        Assert.Equal(0, (await Run(["credential", "set", "gm", "--user", GreenMail.User, "--password-stdin", "--json"], secret + "\n")).Exit);
        Assert.Equal(secret, _h.Credentials.Entries["Mailgrove/gm"].Secret);
        var test = await Run(["account", "test", "gm", "--json"]);
        Assert.Equal(0, test.Exit);
        Assert.True(test.Json().GetProperty("ok").GetBoolean(), test.All);

        // ---- first run: everything is archived and nothing is deleted (deleting is off)
        var first = await Run(["run", "--json"]);
        Assert.Equal(0, first.Exit);
        Assert.Equal(Mails, first.Json().GetProperty("added").GetInt32());
        Assert.Equal(0, first.Json().GetProperty("deleted").GetInt32());
        Assert.Equal(Mails, await gm.InboxCountAsync());

        var search = await Run(["search", "Angebot", "--json"]);
        Assert.Equal(Mails, search.Json().GetProperty("total").GetInt32());

        // ---- deleting on (needs --yes without a terminal)
        var refused = await Run(["retention", "set", "gm", "--delete", "--delete-older-than", "1", "--json"]);
        Assert.Equal(2, refused.Exit);
        var retention = await Run(["retention", "set", "gm", "--delete", "--delete-older-than", "1", "--yes", "--json"]);
        Assert.Equal(0, retention.Exit);
        Assert.Contains(retention.Json().GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("1 required copy"));

        // ---- the next run deletes, after the safety checks
        Assert.Equal(Mails, await gm.InboxCountAsync());
        var second = await Run(["run", "--json"]);
        Assert.True(second.Exit == 0, $"exit {second.Exit}: {second.All}");
        Assert.Equal(Mails, second.Json().GetProperty("deleted").GetInt32());
        Assert.Equal(0, await gm.InboxCountAsync());

        // ---- the archive still holds everything
        Assert.Equal(Mails, (await Run(["search", "Angebot", "--json"])).Json().GetProperty("total").GetInt32());
        var verify = await Run(["verify", "--json"]);
        Assert.Equal(0, verify.Exit);
        Assert.True(verify.Json().GetProperty("ok").GetBoolean());
        Assert.Equal(Mails, verify.Json().GetProperty("uniqueMessages").GetInt32());
        Assert.Equal(0, (await Run(["verify", "--deep", "--json"])).Exit);

        // ---- the settings file is the plain settings model, valid, stable on load and save, and has what the commands set
        var settings = _h.Settings;
        Assert.Equal(share, settings.Storages.Single().Path);
        Assert.True(settings.Storages.Single().Required);
        var account = settings.Accounts.Single();
        Assert.Equal(("gm", SourceKind.Imap, "127.0.0.1", gm.ImapPort, false, "Mailgrove/gm"), (account.Id, account.Kind, account.ImapHost, account.ImapPort, account.ImapSsl, account.CredentialTarget));
        Assert.True(account.Retention.DeleteFromSourceAfterArchive);
        Assert.Equal(1, account.Retention.DeleteOlderThanDays);
        Assert.Equal(ScheduleMode.Manual, settings.Schedule.Mode);
        // Loading and saving again (what the window does) changes nothing in the file: the CLI wrote the same model the window reads and writes.
        var before = File.ReadAllText(_h.SettingsPath);
        new SettingsService(_h.SettingsPath).Save(settings);
        Assert.Equal(before, File.ReadAllText(_h.SettingsPath));
        Assert.Equal(0, (await Run(["config", "validate", "--json"])).Exit);

        // ---- no password in any output, file or log
        Assert.DoesNotContain(secret, string.Join('\n', outputs));
        foreach (var f in Directory.EnumerateFiles(_h.Dir, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".db", StringComparison.OrdinalIgnoreCase)))
            Assert.DoesNotContain(secret, File.ReadAllText(f));
        Assert.True(Directory.EnumerateFiles(Path.Combine(_h.Dir, "logs")).Any(), "the run wrote no log, so the log check proves nothing");
    }
}
