using Xunit;

namespace Mailgrove.Outlook.LiveTests;

[CollectionDefinition("Outlook")]
public sealed class OutlookCollection : ICollectionFixture<StoreFixture>;

/// <summary>
/// One test PST for all live tests (attached in the constructor, detached and deleted in Dispose). The base data set is
/// synthetic; each test that changes something creates its own folders.
/// </summary>
public sealed class StoreFixture : IDisposable
{
    internal TestStore? Store { get; }
    internal DateTime Now { get; } = DateTime.Now;

    /// <summary>Subject → EntryID of the seeded mails.</summary>
    internal Dictionary<string, string> Seeded { get; } = new();

    public const string Umlaut = "Übergrößen-Ärger";
    public const string OldSubject = "Rechnung für Müller – Größe äöüß „Test“";
    public const string YoungSubject = "Jung: Angebot Köln";

    /// <summary>Temp folders of earlier runs (.msg staging, export copies). Outlook keeps a file handle for a moment, so best effort.</summary>
    internal static void CleanTemp()
    {
        try
        {
            if (!Directory.Exists(LiveGate.ScratchDir)) return;
            foreach (var dir in Directory.EnumerateDirectories(LiveGate.ScratchDir, "msg-*"))
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var file in Directory.EnumerateFiles(LiveGate.ScratchDir, "export-*.msg"))
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
    }

    public StoreFixture()
    {
        if (LiveGate.SkipReason is not null) return;   // skipped run: touch nothing
        CleanTemp();
        Store = TestStore.Create(LiveGate.TestPstPath, LiveGate.TestStoreName);
        try
        {
            Seed();
        }
        catch (Exception seedFailure)
        {
            // Detach again, but never let a cleanup problem hide the real failure.
            try { Store.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException("Seed fehlgeschlagen; Aufräumen ebenfalls", seedFailure, cleanup); }
            throw;
        }
    }

    private void Add(string folder, string subject, DateTime? received, bool deleted = false, string? attachment = null)
    {
        var mail = new TestMail(subject, $"Synthetischer Testtext für „{subject}“: Größe, Übung, Straße.", "Jürgen Müller",
            "juergen.mueller@example.test", "erika.mustermann@example.test", received, attachment, attachment is null ? null : "Anhang mit Ümläuten: äöüß");
        Seeded[subject] = Store!.AddMail(folder, mail, deleted);
    }

    private void Seed()
    {
        Add("Posteingang", OldSubject, Now.AddDays(-45), attachment: "bericht-ä.txt");
        Add("Posteingang", YoungSubject, Now.AddDays(-3));
        Add("Posteingang/Rechnungen 2024", "Alt: Rechnung 2024", Now.AddDays(-400));
        Add(Umlaut, "Alt: Umlautordner", Now.AddDays(-100));
        Add("Entwürfe", "Datiert: Entwurf-Mail", Now.AddDays(-60));
        Add("Entwürfe", "Undatiert A", null);
        Add("Entwürfe", "Undatiert B", null);
        Add("", "Papierkorb: alte Mail", Now.AddDays(-200), deleted: true);
    }

    public void Dispose()
    {
        try { Store?.Dispose(); }
        finally
        {
            GC.Collect(); GC.WaitForPendingFinalizers();
            CleanTemp();
            if (Store is not null) AgentRunner.DeleteBuild();
        }
    }
}
