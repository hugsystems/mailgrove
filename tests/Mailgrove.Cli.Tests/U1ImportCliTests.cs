using System.Runtime.CompilerServices;
using Mailgrove.Contracts;

namespace Mailgrove.Cli.Tests;

/// <summary>
/// U1: <c>import-pst</c> makes an import entry (not an account), can analyse first, continues with the same file, and removing the entry
/// keeps the archived mails. The whole real stack runs in a temp folder; the PST is read directly (no Outlook is involved).
/// </summary>
[Collection("cli")]
public sealed class U1ImportCliTests : IDisposable
{
    private readonly CliHarness _h = new();

    public void Dispose() => _h.Dispose();

    private static string TestPst([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "Mailgrove.Sources.Tests", "TestData", "example-2013.ost"));

    private string Prepare()
    {
        var pst = Path.Combine(_h.Dir, "Alt 2013.pst");
        File.Copy(TestPst(), pst);
        _h.Seed(new AppSettings
        {
            LocalDataDir = _h.Dir,
            PstImport = PstImportMode.Reconstruct,   // never through the running Outlook of the machine
            Storages = [new StorageTarget { Id = "lokal", DisplayName = "Lokal", Kind = StorageKind.LocalFolder, Path = _h.StorageDir }],
        });
        return pst;
    }

    [Fact]
    public async Task Analyze_reports_mails_folders_size_and_an_estimate_and_changes_nothing()
    {
        var pst = Prepare();

        var r = await _h.RunAsync("import-pst", pst, "--analyze", "--json");

        Assert.Equal(0, r.Exit);
        var json = r.Json();
        Assert.Equal(3, json.GetProperty("analysis").GetProperty("mails").GetInt64());
        Assert.Equal(2, json.GetProperty("analysis").GetProperty("folders").GetInt32());
        Assert.Equal(new FileInfo(pst).Length, json.GetProperty("analysis").GetProperty("bytes").GetInt64());
        Assert.True(json.GetProperty("estimate").GetProperty("highSeconds").GetDouble() >= json.GetProperty("estimate").GetProperty("lowSeconds").GetDouble());
        Assert.Empty(_h.Settings.Imports);                            // looking is not importing
    }

    [Fact]
    public async Task Import_makes_an_entry_with_the_address_and_no_account_and_the_same_file_again_adds_nothing_new()
    {
        var pst = Prepare();

        var first = await _h.RunAsync("import-pst", pst, "--address", "Me@Example.test");
        Assert.True(first.Exit == 0, first.All);
        var entry = Assert.Single(_h.Settings.Imports);
        Assert.Equal("me@example.test", entry.EmailAddress);
        Assert.Equal("Alt 2013.pst", entry.DisplayName);
        Assert.Empty(_h.Settings.Accounts);                           // an import is no account

        var accounts = (await _h.RunAsync("accounts", "--json")).Json().GetProperty("accounts");
        var archived = Assert.Single(accounts.EnumerateArray());
        Assert.Equal(entry.Id, archived.GetProperty("id").GetString());
        Assert.Equal(3, archived.GetProperty("count").GetInt64());
        Assert.Equal("pst", archived.GetProperty("kind").GetString());
        Assert.Equal("me@example.test", archived.GetProperty("address").GetString());   // the address view groups it

        var again = await _h.RunAsync("import-pst", pst);
        Assert.True(again.Exit == 0, again.All);
        Assert.Single(_h.Settings.Imports);                           // the same entry, so the cursor of the first run is reused
        Assert.Equal("me@example.test", _h.Settings.Imports[0].EmailAddress);   // no address given: the old one stays
        Assert.Equal(3, (await _h.RunAsync("accounts", "--json")).Json().GetProperty("accounts")[0].GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task Removing_the_entry_keeps_the_archived_mails_and_the_PST_file()
    {
        var pst = Prepare();
        Assert.Equal(0, (await _h.RunAsync("import-pst", pst)).Exit);
        var id = Assert.Single(_h.Settings.Imports).Id;

        var list = await _h.RunAsync("import", "list", "--json");
        Assert.Equal(id, list.Json().GetProperty("imports")[0].GetProperty("id").GetString());

        Assert.Equal(2, (await _h.RunAsync("import", "remove", id)).Exit);                 // needs --yes
        Assert.Single(_h.Settings.Imports);
        var removed = await _h.RunAsync("import", "remove", id, "--yes");
        Assert.True(removed.Exit == 0, removed.All);

        Assert.Empty(_h.Settings.Imports);
        Assert.True(File.Exists(pst));                                                       // never changed
        Assert.Equal(3, (await _h.RunAsync("accounts", "--json")).Json().GetProperty("accounts")[0].GetProperty("count").GetInt64());   // the archive is append-only
    }

    [Fact]
    public async Task A_bad_address_is_refused_before_anything_is_saved_or_imported()
    {
        var pst = Prepare();

        var r = await _h.RunAsync("import-pst", pst, "--address", "no address", "--json");

        Assert.NotEqual(0, r.Exit);
        Assert.Empty(_h.Settings.Imports);
    }
}
