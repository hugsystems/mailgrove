using Mailgrove.Composition;
using Mailgrove.Contracts;

namespace Mailgrove.Engine.Tests;

/// <summary>U1: adding and removing import entries (shared by the GUI import dialog and the CLI import-pst).</summary>
public sealed class U1ImportEditsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-u1-" + Guid.NewGuid().ToString("N"));

    public U1ImportEditsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private string Pst(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "x");
        return p;
    }

    [Fact]
    public void AddImport_CreatesAnEntry_NotAnAccount()
    {
        var path = Pst("Alt 2019.pst");

        var s = ConfigurationEdits.AddImport(new AppSettings(), path, "Me@Example.test").Settings;

        Assert.Empty(s.Accounts);
        var entry = Assert.Single(s.Imports);
        Assert.Equal("Alt 2019.pst", entry.DisplayName);
        Assert.Equal("me@example.test", entry.EmailAddress);
        Assert.Equal(Path.GetFullPath(path), entry.PstFilePath);
        Assert.StartsWith("import-", entry.Id);
    }

    [Fact]
    public void AddImport_SameFileAgain_ReusesTheEntry_SoACancelledImportContinues()
    {
        var path = Pst("a.pst");
        var first = ConfigurationEdits.AddImport(new AppSettings(), path, null).Settings;

        var second = ConfigurationEdits.AddImport(first, path.ToUpperInvariant().Replace("A.PST", "a.pst"), "me@example.test").Settings;

        var entry = Assert.Single(second.Imports);
        Assert.Equal(first.Imports[0].Id, entry.Id);            // same id = same cursor key = continues where it stopped
        Assert.Equal("me@example.test", entry.EmailAddress);    // a newly given address is taken
    }

    [Fact]
    public void AddImport_SameFileWithoutAddress_KeepsTheAddress()
    {
        var path = Pst("a.pst");
        var first = ConfigurationEdits.AddImport(new AppSettings(), path, "me@example.test").Settings;

        var again = ConfigurationEdits.AddImport(first, path, null).Settings;

        Assert.Equal("me@example.test", Assert.Single(again.Imports).EmailAddress);
    }

    [Fact]
    public void AddImport_TwoFilesWithTheSameName_GetDifferentIds()
    {
        var a = Pst("x.pst");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        var b = Path.Combine(_dir, "sub", "x.pst");
        File.WriteAllText(b, "y");

        var s = ConfigurationEdits.AddImport(ConfigurationEdits.AddImport(new AppSettings(), a, null).Settings, b, null).Settings;

        Assert.Equal(2, s.Imports.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public void AddImport_RejectsMissingFile_AndBadAddress()
    {
        Assert.Throws<ConfigurationException>(() => ConfigurationEdits.AddImport(new AppSettings(), Path.Combine(_dir, "gibt-es-nicht.pst"), null));
        Assert.Throws<ConfigurationException>(() => ConfigurationEdits.AddImport(new AppSettings(), "", null));
        var path = Pst("a.pst");
        Assert.Throws<ConfigurationException>(() => ConfigurationEdits.AddImport(new AppSettings(), path, "kein adresse"));
    }

    [Fact]
    public void RemoveImport_OnlyRemovesTheEntry_AndSaysThatMailsAndFileStay()
    {
        var path = Pst("a.pst");
        var s = ConfigurationEdits.AddImport(new AppSettings { Accounts = [new AccountSettings { Id = "imap", DisplayName = "i", Kind = SourceKind.Imap }] }, path, null).Settings;

        var change = ConfigurationEdits.RemoveImport(s, s.Imports[0].Id);

        Assert.Empty(change.Settings.Imports);
        Assert.Single(change.Settings.Accounts);                // nothing else is touched
        Assert.True(File.Exists(path));                         // the PST is never changed
        Assert.True(change.Destructive);
        Assert.Equal(Mailgrove.Localization.Loc.Format("Cfg.RemoveImportReason", "a.pst"), change.DestructiveReason);
    }

    [Fact]
    public void RemoveImportText_SaysThatTheMailsStayAndTheFileIsNotChanged()
    {
        using (Mailgrove.Localization.Loc.Scope("en"))
            Assert.Equal("Removes the import entry 'a.pst'. The archived emails stay. The PST file is not changed.",
                Mailgrove.Localization.Loc.Format("Cfg.RemoveImportReason", "a.pst"));
        using (Mailgrove.Localization.Loc.Scope("de"))
            Assert.Equal("Entfernt nur den Import-Eintrag „a.pst“. Die archivierten Mails bleiben. Die PST-Datei wird nicht verändert.",
                Mailgrove.Localization.Loc.Format("Cfg.RemoveImportReason", "a.pst"));
    }

    [Fact]
    public void RemoveImport_UnknownId_Throws() =>
        Assert.Throws<ConfigurationException>(() => ConfigurationEdits.RemoveImport(new AppSettings(), "nope"));
}
