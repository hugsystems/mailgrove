using System.IO.Compression;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Index;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Step B: the agent (separate process) against the test PST, with temporary settings in %TEMP%.</summary>
[Collection("Outlook")]
public sealed class AgentEndToEndLiveTests(StoreFixture fx, ITestOutputHelper output) : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "mailgrove-live-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private AppSettings Settings(string name, IReadOnlyList<AccountSettings> accounts, PstImportMode pst = PstImportMode.Auto) => new()
    {
        Storages = [new StorageTarget { Id = "lokal", DisplayName = "Lokal (Test)", Kind = StorageKind.LocalFolder, Path = Path.Combine(_tmp, name, "archiv"), Required = true }],
        LocalDataDir = Path.Combine(_tmp, name, "data"),
        Schedule = new ScheduleSettings { Enabled = false, RunAtLogon = false, RunOnIdle = false, CatchUpMissedRuns = false },
        Accounts = accounts,
        PstImport = pst,
    };

    private static TestMail Mail(string subject, DateTime received, string? attachment = null) =>
        new(subject, $"Synthetischer Text zu „{subject}“: Größe, Übung, Straße.", "Jürgen Müller", "juergen.mueller@example.test",
            "erika.mustermann@example.test", received, attachment, attachment is null ? null : "Anhang mit Ümläuten: äöüß");

    // ---- B1: run --dry-run-delete, run, verify --deep, search ------------------------------------------------------

    [LiveFact]
    public void B1_Agent_DryRun_Run_Verify_Search_OnlyOldTestMailsAreDeleted()
    {
        const string folder = "E2E";
        fx.Store!.AddMail(folder, Mail("E2E Alt 1 Rechnung Größe", fx.Now.AddDays(-60), "alt-1.txt"));
        fx.Store.AddMail(folder, Mail("E2E Alt 2 Müller Übersicht", fx.Now.AddDays(-61)));
        fx.Store.AddMail(folder, Mail("E2E Alt 3 Ärger Straße", fx.Now.AddDays(-62)));
        fx.Store.AddMail(folder, Mail("E2E Jung 1 Angebot", fx.Now.AddDays(-3)));
        fx.Store.AddMail(folder, Mail("E2E Jung 2 Köln", fx.Now.AddDays(-2)));

        // Only the E2E folder takes part: every other folder of the test PST is excluded.
        var excluded = fx.Store.Snapshot().Select(i => i.FolderPath.Split('/')[0]).Where(f => f != folder).Distinct().ToList();
        var account = new AccountSettings
        {
            Id = "live-pst", DisplayName = "Live-Test-PST", Kind = SourceKind.OutlookStore,
            OutlookStoreFilePath = fx.Store.FilePath,                 // by path, never by display name
            ExcludedFolders = excluded,
            Retention = new RetentionSettings { ArchiveOlderThanDays = 30, DeleteFromSourceAfterArchive = true, DeleteOlderThanDays = 30, PermanentDelete = false },
        };
        var settings = Settings("b1", [account]);
        var settingsPath = Path.Combine(_tmp, "b1", "settings.json");
        AgentRunner.WriteSettings(settingsPath, settings);
        var before = fx.Store.Snapshot();

        // 1) Probelauf
        var dry = AgentRunner.Agent(settingsPath, settings.LocalDataDir, "run", "--account", "live-pst", "--dry-run-delete");
        output.WriteLine($"run --dry-run-delete: Exit {dry.ExitCode}\n{dry.All}");
        Assert.Equal(0, dry.ExitCode);
        Assert.Contains("New: 3", dry.Out);
        Assert.Contains("deleting rehearsal: 3 emails affected", dry.Out);
        Assert.Contains("deleted from source: 0", dry.Out);
        AssertSame(before, fx.Store.Snapshot(), "The rehearsal must not change anything in the PST");

        // 2) echter Lauf
        var run = AgentRunner.Agent(settingsPath, settings.LocalDataDir, "run", "--account", "live-pst");
        output.WriteLine($"run: Exit {run.ExitCode}\n{run.All}");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("deleted from source: 3", run.Out);

        var after = fx.Store.Snapshot();
        var deletedName = fx.Store.DeletedItemsFolderName();
        var expected = before.Select(i => (i.FolderPath, i.Subject)).ToList();
        expected.RemoveAll(i => i.FolderPath == folder && i.Subject.StartsWith("E2E Alt"));
        expected.AddRange(before.Where(i => i.FolderPath == folder && i.Subject.StartsWith("E2E Alt")).Select(i => (deletedName, i.Subject)));
        Assert.Equal(expected.OrderBy(x => x.Item1).ThenBy(x => x.Item2),
                     after.Select(i => (i.FolderPath, i.Subject)).OrderBy(x => x.Item1).ThenBy(x => x.Item2));

        // 3) verify --deep
        var verify = AgentRunner.Agent(settingsPath, settings.LocalDataDir, "verify", "--deep");
        output.WriteLine($"verify --deep: Exit {verify.ExitCode}\n{verify.All}");
        Assert.Equal(0, verify.ExitCode);
        Assert.Contains("Problems: 0", verify.Out);

        // 4) search
        var search = AgentRunner.Agent(settingsPath, settings.LocalDataDir, "search", "E2E");
        output.WriteLine($"search E2E: Exit {search.ExitCode}\n{search.All}");
        Assert.Equal(0, search.ExitCode);
        Assert.Contains("3 results", search.Out);
        Assert.Contains("E2E Alt 1 Rechnung Größe", search.Out);
        Assert.DoesNotContain("E2E Jung", search.Out);   // young mails were not archived (ArchiveOlderThanDays = 30)

        // 5) second real run: nothing left to delete, no errors
        var again = AgentRunner.Agent(settingsPath, settings.LocalDataDir, "run", "--account", "live-pst");
        output.WriteLine($"run (2.): Exit {again.ExitCode}\n{again.All}");
        Assert.Equal(0, again.ExitCode);
        Assert.Contains("deleted from source: 0", again.Out);
        AssertSame(after, fx.Store.Snapshot(), "A second run must not change anything any more");
    }

    private static void AssertSame(List<StoredItem> a, List<StoredItem> b, string message)
    {
        Assert.True(a.Select(i => (i.FolderPath, i.Subject)).OrderBy(x => x).SequenceEqual(b.Select(i => (i.FolderPath, i.Subject)).OrderBy(x => x)), message);
    }

    // ---- B2: PST import through Outlook COM (.msg) versus XstReader rebuild (.eml) ---------------------------------

    [LiveFact]
    public void B2_PstImport_ViaOutlookCom_IsLossless_AndDiffersFromReconstruct()
    {
        // A second, separate test PST (a file; it is only attached to the profile for the import itself).
        TestStore import = TestStore.Create(LiveGate.ImportPstPath, "Mailgrove-Import");
        var importPath = import.FilePath;
        try
        {
            import.AddMail("Import", Mail("Import 1 Rechnung Größe", fx.Now.AddDays(-20), "import-ä.txt"));
            var foreignId = import.AddMail("Import", Mail("Import 2 Müller Übersicht", fx.Now.AddDays(-19)));
            import.AddMail("Import/Unterordner", Mail("Import 3 Ärger Straße", fx.Now.AddDays(-18), "zweiter.txt"));

            // Store check of the delete path: an EntryID that belongs to the OTHER test PST, handed to a source that is bound to the
            // main test PST (while both are attached). Outlook may resolve such an id anyway; the source must refuse and delete nothing.
            var itemsBefore = import.Snapshot().Count;
            using (var wrongSource = new Mailgrove.Sources.Outlook.OutlookComMailSource(new AccountSettings
            {
                Id = "live", DisplayName = "Live", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = fx.Store!.FilePath,
            }))
            {
                var envelope = new MessageEnvelope
                {
                    AccountId = "live", FolderPath = "Import", Source = SourceKind.OutlookStore, Format = MessageFormat.Msg,
                    SourceItemId = foreignId, Date = DateTimeOffset.UtcNow, Subject = "x", From = "x",
                };
                foreach (var permanent in new[] { false, true })
                {
                    // Since 1.3.2 an item that this source has not read is left alone before Outlook is asked for it.
                    ((IDeletableSource)wrongSource).DeleteAsync([envelope], permanent, CancellationToken.None).GetAwaiter().GetResult();
                    Assert.Equal([foreignId], wrongSource.LeftAlone);
                }
            }
            Assert.Equal(itemsBefore, import.Snapshot().Count);
            Assert.DoesNotContain(import.Snapshot(), i => i.FolderPath != "Import" && i.FolderPath != "Import/Unterordner" && i.Subject.StartsWith("Import 2"));
        }
        finally
        {
            import.Dispose();   // detach again: from here on the PST is only a file
        }
        output.WriteLine($"Import-PST bereit; Stores im Profil wieder bei {fx.Store!.CurrentStoreCount()} (vorher {fx.Store.StoresBefore + 1} inkl. Test-PST)");
        Assert.Equal(fx.Store.StoresBefore + 1, fx.Store.CurrentStoreCount());

        var account = new AccountSettings { Id = "imp", DisplayName = "Import", Kind = SourceKind.PstFile, PstFilePath = importPath };

        var viaOutlook = Settings("imp-outlook", [account], PstImportMode.OutlookCom);
        var pathO = Path.Combine(_tmp, "imp-outlook", "settings.json");
        AgentRunner.WriteSettings(pathO, viaOutlook);
        var runO = AgentRunner.Agent(pathO, viaOutlook.LocalDataDir, "import-pst", importPath, "--account", "imp");
        output.WriteLine($"import-pst (Outlook-COM): Exit {runO.ExitCode}\n{runO.All}");
        Assert.Equal(0, runO.ExitCode);
        Assert.Contains("Import: new 3", runO.Out);
        Assert.Equal(fx.Store.StoresBefore + 1, fx.Store.CurrentStoreCount());   // the import PST was detached again

        var viaXst = Settings("imp-xst", [account], PstImportMode.Reconstruct);
        var pathX = Path.Combine(_tmp, "imp-xst", "settings.json");
        AgentRunner.WriteSettings(pathX, viaXst);
        var runX = AgentRunner.Agent(pathX, viaXst.LocalDataDir, "import-pst", importPath, "--account", "imp");
        output.WriteLine($"import-pst (XstReader): Exit {runX.ExitCode}\n{runX.All}");

        CompareImports(Path.Combine(_tmp, "imp-outlook", "archiv"), runX.ExitCode == 0 ? Path.Combine(_tmp, "imp-xst", "archiv") : null,
            runX.ExitCode == 0 ? null : $"XstReader-Nachbau nicht möglich (Exit {runX.ExitCode}): {runX.Err.Trim()}", "import-vergleich.txt");
    }

    /// <summary>
    /// B3: the same comparison, but with the XstReader rebuild FIRST. Outlook keeps a freshly detached PST locked for a long time
    /// (measured: minutes up to ~20), so this test only runs when the import PST of an earlier run can be read again.
    /// </summary>
    [LiveFact]
    public void B3_PstImport_XstReaderRebuild_VersusOutlookCom_ListsDifferences()
    {
        var importPath = Directory.EnumerateFiles(LiveGate.ScratchDir, "mt-import*.pst").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (importPath is null) { output.WriteLine("B3 übersprungen: keine Import-PST vorhanden (B2 zuerst laufen lassen)."); return; }
        try
        {
            // Outlook locks byte ranges of the file after detaching it: read the real header (magic "!BDN") and a bit more.
            using var probe = new FileStream(importPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[4096];
            var read = probe.Read(header, 0, header.Length);
            if (read < header.Length || header[0] != (byte)'!' || header[1] != (byte)'B' || header[2] != (byte)'D' || header[3] != (byte)'N')
            { output.WriteLine($"B3 übersprungen: {Path.GetFileName(importPath)} liefert noch keinen gültigen PST-Header (von Outlook gehalten)."); return; }
        }
        catch (IOException ex) { output.WriteLine($"B3 übersprungen: {Path.GetFileName(importPath)} ist noch von Outlook gesperrt ({ex.Message.Trim()})."); return; }

        var account = new AccountSettings { Id = "imp", DisplayName = "Import", Kind = SourceKind.PstFile, PstFilePath = importPath };
        var viaXst = Settings("imp3-xst", [account], PstImportMode.Reconstruct);
        var pathX = Path.Combine(_tmp, "imp3-xst", "settings.json");
        AgentRunner.WriteSettings(pathX, viaXst);
        var runX = AgentRunner.Agent(pathX, viaXst.LocalDataDir, "import-pst", importPath, "--account", "imp");
        output.WriteLine($"import-pst (XstReader): Exit {runX.ExitCode}\n{runX.All}");
        Assert.Equal(0, runX.ExitCode);

        var viaOutlook = Settings("imp3-outlook", [account], PstImportMode.OutlookCom);
        var pathO = Path.Combine(_tmp, "imp3-outlook", "settings.json");
        AgentRunner.WriteSettings(pathO, viaOutlook);
        var runO = AgentRunner.Agent(pathO, viaOutlook.LocalDataDir, "import-pst", importPath, "--account", "imp");
        output.WriteLine($"import-pst (Outlook-COM): Exit {runO.ExitCode}\n{runO.All}");
        Assert.Equal(0, runO.ExitCode);
        Assert.Equal(fx.Store!.StoresBefore + 1, fx.Store.CurrentStoreCount());   // detached again

        CompareImports(Path.Combine(_tmp, "imp3-outlook", "archiv"), Path.Combine(_tmp, "imp3-xst", "archiv"), null, "import-vergleich-xst.txt");
    }

    private void CompareImports(string outlookDir, string? xstDir, string? xstFailure, string reportFile)
    {
        var o = ReadArchive(outlookDir);
        Assert.Equal(3, o.Count);
        Assert.All(o, m => Assert.Equal(MessageFormat.Msg, m.Format));
        var report = new StringBuilder();
        report.AppendLine($"Outlook-COM: {o.Count} Mails, Format {string.Join("/", o.Select(m => m.Format).Distinct())}");
        foreach (var m in o.OrderBy(m => m.Subject))
            report.AppendLine($"  [COM] '{m.Subject}' von '{m.From}' an '{string.Join(";", m.To)}' Anhänge: {string.Join(",", m.Attachments)} Text: '{Norm(m.Text)}'");

        // lossless check against what was put into the PST
        var one = o.Single(m => m.Subject == "Import 1 Rechnung Größe");
        Assert.Contains("juergen.mueller@example.test", one.From, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["import-ä.txt"], one.Attachments);
        Assert.Contains("Größe, Übung, Straße", one.Text);
        Assert.Equal(["zweiter.txt"], o.Single(m => m.Subject == "Import 3 Ärger Straße").Attachments);
        Assert.Contains(o, m => m.FolderHint.Contains("Unterordner"));

        if (xstDir is not null)
        {
            var x = ReadArchive(xstDir!);
            report.AppendLine($"XstReader-Nachbau: {x.Count} Mails, Format {string.Join("/", x.Select(m => m.Format).Distinct())}");
            foreach (var m in x.OrderBy(m => m.Subject))
                report.AppendLine($"  [XST] '{m.Subject}' von '{m.From}' an '{string.Join(";", m.To)}' Anhänge: {string.Join(",", m.Attachments)} Text: '{Norm(m.Text)}'");
            report.AppendLine("Unterschiede:");
            foreach (var m in o.OrderBy(m => m.Subject))
            {
                // Match by the ASCII prefix ("Import 1"): the XstReader rebuild garbles umlauts in subjects (measured), see below.
                var other = x.FirstOrDefault(y => y.Subject.StartsWith(m.Subject[..8], StringComparison.Ordinal));
                if (other is null) { report.AppendLine($"  '{m.Subject}': im Nachbau nicht vorhanden"); continue; }
                if (m.From != other.From) report.AppendLine($"  '{m.Subject}': Absender COM '{m.From}' / XST '{other.From}'");
                if (!m.To.SequenceEqual(other.To)) report.AppendLine($"  '{m.Subject}': Empfänger COM '{string.Join(";", m.To)}' / XST '{string.Join(";", other.To)}'");
                if (!m.Attachments.SequenceEqual(other.Attachments)) report.AppendLine($"  '{m.Subject}': Anhänge COM '{string.Join(",", m.Attachments)}' / XST '{string.Join(",", other.Attachments)}'");
                if (Norm(m.Text) != Norm(other.Text)) report.AppendLine($"  '{m.Subject}': Text COM '{Norm(m.Text)}' / XST '{Norm(other.Text)}'");
                if (m.Date != other.Date) report.AppendLine($"  '{m.Subject}': Datum COM {m.Date:o} / XST {other.Date:o}");
                if (m.FolderHint != other.FolderHint) report.AppendLine($"  '{m.Subject}': Ordner COM '{m.FolderHint}' / XST '{other.FolderHint}'");
                if (m.Size != other.Size) report.AppendLine($"  '{m.Subject}': Rohgröße COM {m.Size} B (.msg) / XST {other.Size} B (.eml)");
            }
        }
        else
        {
            report.AppendLine(xstFailure ?? "XstReader-Nachbau nicht verfügbar");
        }
        output.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(LiveGate.ScratchDir, reportFile), report.ToString(), new UTF8Encoding(false));
    }

    private sealed record Archived(string Subject, string From, string[] To, string[] Attachments, string Text, DateTimeOffset? Date, string FolderHint, MessageFormat Format, long Size);

    private static string Norm(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Reads every .msg/.eml of all pack ZIPs below a storage folder and parses it like the app does.</summary>
    private static List<Archived> ReadArchive(string storageDir)
    {
        var parser = new MessageParser();
        var list = new List<Archived>();
        foreach (var zip in Directory.EnumerateFiles(storageDir, "*.zip", SearchOption.AllDirectories))
        {
            using var za = ZipFile.OpenRead(zip);
            var manifest = za.GetEntry("manifest.jsonl");
            var folders = new Dictionary<string, string>();
            if (manifest is not null)
            {
                using var r = new StreamReader(manifest.Open());
                while (r.ReadLine() is { } line)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var file = root.TryGetProperty("file", out var f) ? f.GetString() : root.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var folder = root.TryGetProperty("folderPath", out var fp) ? fp.GetString() : root.TryGetProperty("folder", out var fo) ? fo.GetString() : "";
                    if (file is not null) folders[file] = folder ?? "";
                }
            }
            foreach (var entry in za.Entries.Where(e => e.Name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)))
            {
                var format = entry.Name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase) ? MessageFormat.Msg : MessageFormat.Eml;
                using var ms = new MemoryStream();
                using (var s = entry.Open()) s.CopyTo(ms);
                ms.Position = 0;
                var parsed = parser.Parse(ms, format);
                var e = parsed.Envelope;
                list.Add(new Archived(e.Subject, e.From, e.To.ToArray(), parsed.Attachments.Select(a => a.FileName).ToArray(), parsed.TextBody,
                    e.Date, folders.TryGetValue(entry.FullName, out var h) ? h : folders.GetValueOrDefault(entry.Name, ""), format, entry.Length));
            }
        }
        return list;
    }
}
