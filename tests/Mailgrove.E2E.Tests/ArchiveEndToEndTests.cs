using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Credentials;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.E2E.Tests;

/// <summary>
/// Real end-to-end run, no fakes: GreenMail (Docker) with two accounts and ~300 synthetic mails, the real agent exe as a separate
/// process, real archive on a share (SMB admin share over loopback if it works, else a local folder), real SQLite index.
/// Every step is recorded in a report (printed, and written to the file named in MAILGROVE_E2E_REPORT).
/// MAILGROVE_E2E_KEEP=1 keeps data folder and share (for the app screenshots); the container and the credentials are always removed.
/// </summary>
[Collection("agent-e2e")]   // both E2E classes use the same loopback share folder: never in parallel
public sealed class ArchiveEndToEndTests(ITestOutputHelper output)
{
    private readonly StringBuilder _report = new();

    private void Step(string text)
    {
        output.WriteLine(text);
        _report.AppendLine(text);
    }

    [DockerFact]
    public async Task FullScenario_RunSearchIncrementalDeleteRebuildVerifyExpandShareGonePst()
    {
        var keep = Environment.GetEnvironmentVariable("MAILGROVE_E2E_KEEP") == "1";
        var root = Path.Combine(Path.GetTempPath(), "mailgrove-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(root, "data");
        Directory.CreateDirectory(dataDir);
        var (share, smb, shareNote) = ShareChooser.Choose(root);
        var away = share + "-weg";
        var targetA = "Mailgrove-E2E/" + Guid.NewGuid().ToString("N")[..8] + "-a";
        var targetB = "Mailgrove-E2E/" + Guid.NewGuid().ToString("N")[..8] + "-b";
        var creds = new WindowsCredentialStore();
        GreenMail? gm = null;
        try
        {
            Step($"Storage location: {share}");
            Step($"SMB real getestet: {(smb ? "JA" : "NEIN")} ({shareNote})");
            Directory.CreateDirectory(share);

            // ------------------------------------------------------------------ 0. server + seed
            gm = await GreenMail.StartAsync();
            creds.Write(targetA, GreenMail.UserA, gm.PasswordA);
            creds.Write(targetB, GreenMail.UserB, gm.PasswordB);

            var seedsA = new List<Seed>();
            for (var i = 0; i < 60; i++) seedsA.Add(SeedFactory.Make("a", "INBOX", i, i % 5 == 0 ? "old" : i % 4 == 0 ? "mid" : "recent"));
            for (var i = 0; i < 39; i++) seedsA.Add(SeedFactory.Make("a", "Rechnungen", 100 + i, (100 + i) % 5 == 0 ? "old" : "recent"));
            seedsA.Add(seedsA[0] with { Folder = "Rechnungen" });                       // the same mail (same bytes) in a second folder; i = 0 is old
            for (var i = 0; i < 30; i++) seedsA.Add(SeedFactory.Make("a", "Projekte/Dachbau", 200 + i, (200 + i) % 5 == 0 ? "old" : "mid"));
            var seedsB = new List<Seed>();
            for (var i = 0; i < 50; i++) seedsB.Add(SeedFactory.Make("b", "INBOX", 300 + i, (300 + i) % 5 == 0 ? "old" : "recent"));
            for (var i = 0; i < 20; i++) seedsB.Add(SeedFactory.Make("b", "Privat", 400 + i, (400 + i) % 5 == 0 ? "old" : "mid"));

            await gm.AppendAsync(GreenMail.UserA, seedsA);
            await gm.AppendAsync(GreenMail.UserB, seedsB);
            // Move-to-trash targets. Account A asks for permanent deletion, but with only one required
            // storage location Mailgrove demotes that to "move to trash" (safety rule D-04), so A needs one too.
            using (var ca = await gm.ConnectAsync(GreenMail.UserA))
            {
                await gm.EnsureFolderAsync(ca, "Trash");
                await ca.DisconnectAsync(true);
            }
            using (var cb = await gm.ConnectAsync(GreenMail.UserB))
            {
                await gm.EnsureFolderAsync(cb, "Trash");
                await cb.DisconnectAsync(true);
            }
            var all = seedsA.Concat(seedsB).ToList();
            var uniqueFirst = all.GroupBy(s => s.MessageId).Select(g => g.First()).ToList();
            var withUmlauts = all.Count(s => s.Subject.Any(ch => "äöüÄÖÜß".Contains(ch)));
            Step($"GreenMail: {all.Count} emails created ({uniqueFirst.Count} distinct), {all.Count(s => s.Attachment)} with attachment, " +
                 $"{all.Count(s => s.Html)} HTML, {all.Count(s => s.InlineImage)} with inline image, {withUmlauts} with umlauts in the subject, 1 email in two folders");
            var before = new Dictionary<string, Dictionary<string, int>>
            {
                ["a"] = await gm.FolderCountsAsync(GreenMail.UserA), ["b"] = await gm.FolderCountsAsync(GreenMail.UserB),
            };
            Assert.Equal(60, before["a"]["INBOX"]);
            Assert.Equal(40, before["a"]["Rechnungen"]);
            Assert.Equal(30, before["a"]["Projekte/Dachbau"]);
            Assert.Equal(50, before["b"]["INBOX"]);

            StorageTarget Target(string id, string path, bool smbKind) => new()
            {
                Id = id, DisplayName = id, Kind = smbKind ? StorageKind.SmbShare : StorageKind.LocalFolder, Path = path,
            };
            AppSettings Settings(bool delete, long packTarget = 512L * 1024 * 1024, IReadOnlyList<StorageTarget>? storages = null) => new()
            {
                Storages = storages ?? [Target("archiv", share, smb)],
                LocalDataDir = dataDir,
                PackTargetBytes = packTarget,
                // The test checks the rebuild path without Outlook; with classic Outlook installed, Auto would go through Outlook COM.
                PstImport = PstImportMode.Reconstruct,
                Accounts =
                [
                    new AccountSettings
                    {
                        Id = "a", DisplayName = "Konto A", Kind = SourceKind.Imap, ImapHost = "127.0.0.1", ImapPort = gm.ImapPort, ImapSsl = false,
                        CredentialTarget = targetA,
                        Retention = new RetentionSettings { DeleteFromSourceAfterArchive = delete, DeleteOlderThanDays = 365, PermanentDelete = true },
                    },
                    new AccountSettings
                    {
                        Id = "b", DisplayName = "Konto B", Kind = SourceKind.Imap, ImapHost = "127.0.0.1", ImapPort = gm.ImapPort, ImapSsl = false,
                        CredentialTarget = targetB,
                        Retention = new RetentionSettings { DeleteFromSourceAfterArchive = delete, DeleteOlderThanDays = 365, PermanentDelete = false },
                    },
                    new AccountSettings { Id = "pst-alt", DisplayName = "PST-Import", Kind = SourceKind.PstFile, Enabled = false },
                ],
            };
            var settingsFile = new SettingsService(Path.Combine(dataDir, "settings.json"));
            settingsFile.Save(Settings(delete: false));

            // ------------------------------------------------------------------ 1. first run
            var run1 = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(run1.ExitCode == 0, "Run 1:\n" + run1.All);
            var added1 = run1.Number(@"New: (\d+)");
            var dup1 = run1.Number(@"duplicates: (\d+)");
            Step($"1. Run `run`: exit 0, new {added1}, duplicates {dup1} (expected {uniqueFirst.Count} / {all.Count - uniqueFirst.Count})");
            Assert.Equal(uniqueFirst.Count, added1);
            Assert.Equal(all.Count - uniqueFirst.Count, dup1);
            Assert.True(File.Exists(Path.Combine(share, "format.json")));
            Assert.True(File.Exists(Path.Combine(share, "README.txt")));
            var packs = Directory.GetFiles(Path.Combine(share, "packs"), "*.zip", SearchOption.AllDirectories);
            var journals = Directory.GetFiles(Path.Combine(share, "journal"), "*.jsonl", SearchOption.AllDirectories);
            Assert.NotEmpty(packs);
            Assert.NotEmpty(journals);
            Assert.True(File.Exists(Path.Combine(dataDir, "index.db")), "Index muss lokal liegen");
            Assert.Empty(Directory.GetFiles(share, "index.db*", SearchOption.AllDirectories));
            Step($"   Storage location contains {packs.Length} archive file(s), {journals.Length} journal file(s), format.json, README.txt; index.db is local in {dataDir}");

            // ------------------------------------------------------------------ 2. search
            async Task<Dictionary<string, long>> SearchAllAsync(IEnumerable<(string Query, int Expected)> queries)
            {
                var result = new Dictionary<string, long>();
                foreach (var (query, expected) in queries)
                {
                    var n = await AgentCli.SearchCountAsync(dataDir, query);
                    Step($"   search `{query}`: {n} results (expected {expected})");
                    Assert.Equal(expected, n);
                    result[query] = n;
                }
                return result;
            }
            List<(string, int)> Queries(IReadOnlyList<Seed> uniq) =>
            [
                ("Müller", uniq.Count(s => s.Words().Contains("muller"))),
                ("muller", uniq.Count(s => s.Words().Contains("muller"))),          // diacritics-insensitive
                ("dachbau", uniq.Count(s => s.Words().Contains("dachbau"))),
                ("Köln", uniq.Count(s => s.Words().Contains("koln"))),
                ("\"Grüße aus Köln\"", uniq.Count(s => s.Subject == "Grüße aus Köln")),
                ("from:buchhaltung", uniq.Count(s => s.FromAddress.StartsWith("buchhaltung"))),
                ("has:attachment", uniq.Count(s => s.Attachment)),
                ("from:buchhaltung has:attachment", uniq.Count(s => s.FromAddress.StartsWith("buchhaltung") && s.Attachment)),
            ];
            Step("2. Search (expected numbers computed from the test data, not from the tool):");
            var counts1 = await SearchAllAsync(Queries(uniqueFirst));

            // ------------------------------------------------------------------ 3. incremental
            var extra = Enumerable.Range(0, 5).Select(i => SeedFactory.Make("a", "INBOX", 500 + i, "recent", "inkrementell")).ToList();
            await gm.AppendAsync(GreenMail.UserA, extra);
            var run2 = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(run2.ExitCode == 0, "Run 2:\n" + run2.All);
            Step($"3. Incremental 2nd run: new {run2.Number(@"New: (\d+)")}, duplicates {run2.Number(@"duplicates: (\d+)")} (expected 5 / 0: only the new emails)");
            Assert.Equal(5, run2.Number(@"New: (\d+)"));
            Assert.Equal(0, run2.Number(@"duplicates: (\d+)"));
            var uniqueAll = uniqueFirst.Concat(extra).ToList();
            Assert.Equal(5, await AgentCli.SearchCountAsync(dataDir, "inkrementell"));

            // ------------------------------------------------------------------ 4. delete pass
            var oldCopies = all.Where(s => (DateTimeOffset.UtcNow - s.Date).TotalDays > 365).ToList();
            var oldA = oldCopies.Count(s => s.Account == "a");
            var oldB = oldCopies.Count(s => s.Account == "b");
            settingsFile.Save(Settings(delete: true));
            var dry = await AgentCli.RunAsync(dataDir, "run", "--dry-run-delete");
            Assert.True(dry.ExitCode == 0, dry.All);
            var wouldDelete = dry.Number(@"rehearsal: (\d+) emails");
            Step($"4. Probelauf `run --dry-run-delete`: {wouldDelete} emails would be deleted (expected {oldCopies.Count} = {oldA} from A + {oldB} from B, per location)");
            Assert.Equal(oldCopies.Count, wouldDelete);
            var afterDry = new Dictionary<string, int>(await gm.FolderCountsAsync(GreenMail.UserA));
            Assert.Equal(before["a"]["INBOX"] + 5, afterDry["INBOX"]);               // nothing deleted by the dry run

            var del = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(del.ExitCode == 0, "Delete run:\n" + del.All);
            var deleted = del.Number(@"deleted from source: (\d+)");
            Step($"   Delete pass `run`: {deleted} deleted from the source (expected {oldCopies.Count}), Exit 0");
            Assert.Equal(oldCopies.Count, deleted);
            var afterA = await gm.FolderCountsAsync(GreenMail.UserA);
            var afterB = await gm.FolderCountsAsync(GreenMail.UserB);
            foreach (var folder in new[] { "INBOX", "Rechnungen", "Projekte/Dachbau" })
            {
                var expected = before["a"][folder] + (folder == "INBOX" ? 5 : 0) - oldCopies.Count(s => s.Account == "a" && s.Folder == folder);
                Assert.Equal(expected, afterA[folder]);
            }
            foreach (var folder in new[] { "INBOX", "Privat" })
                Assert.Equal(before["b"][folder] - oldCopies.Count(s => s.Account == "b" && s.Folder == folder), afterB[folder]);
            Assert.Equal(oldB, afterB["Trash"]);                                       // B: moved to Trash
            Assert.Equal(oldA, afterA["Trash"]);                                       // A: permanent delete demoted to Trash (one required location)
            Assert.Contains("at least two required storage locations", del.All);
            Step($"   GreenMail danach: A INBOX {afterA["INBOX"]}, Rechnungen {afterA["Rechnungen"]}, Projekte/Dachbau {afterA["Projekte/Dachbau"]}; " +
                 $"B INBOX {afterB["INBOX"]}, Privat {afterB["Privat"]}, Trash {afterB["Trash"]}; exactly the old emails are gone, young ones are unchanged");

            var again = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(again.ExitCode == 0, again.All);
            Step($"   Follow-up run: new {again.Number(@"New: (\d+)")}, duplicates {again.Number(@"duplicates: (\d+)")}, deleted {again.Number(@"deleted from source: (\d+)")} (the mails moved to the trash are read again there and skipped: the archive already holds them)");
            Assert.Equal(0, again.Number(@"New: (\d+)"));
            Assert.Equal(0, again.Number(@"deleted from source: (\d+)"));
            Step("   Archive keeps the deleted emails, search (all emails incl. deleted):");
            var counts2 = await SearchAllAsync(Queries(uniqueAll));

            // ------------------------------------------------------------------ 5. rebuild index
            var rebuild = await AgentCli.RunAsync(dataDir, "rebuild-index");
            Assert.True(rebuild.ExitCode == 0, rebuild.All);
            Step($"5. `rebuild-index`: exit 0 ({rebuild.Stdout.Trim().Split('\n').Last().Trim()})");
            Step("   Result counts after the rebuild from the journal:");
            var counts3 = await SearchAllAsync(Queries(uniqueAll));
            Assert.Equal(counts2, counts3);

            // ------------------------------------------------------------------ 6. verify --deep
            var verify = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step($"6. `verify --deep`: exit {verify.ExitCode}, {verify.Stdout.Trim()}");
            Assert.Equal(0, verify.ExitCode);
            Assert.Contains("Problems: 0", verify.Stdout);

            // ------------------------------------------------------------------ 7. open a pack without the tool
            var pack = Directory.GetFiles(Path.Combine(share, "packs"), "*.zip", SearchOption.AllDirectories).OrderBy(p => p).First();
            var expandDir = Path.Combine(root, "expand");
            var ps = Process.Start(new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", $"Expand-Archive -LiteralPath '{pack}' -DestinationPath '{expandDir}'" },
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            })!;
            var psOut = ps.StandardError.ReadToEnd() + ps.StandardOutput.ReadToEnd();
            ps.WaitForExit();
            Assert.True(ps.ExitCode == 0, "Expand-Archive: " + psOut);
            var emls = Directory.GetFiles(expandDir, "*.eml");
            Assert.NotEmpty(emls);
            Assert.True(File.Exists(Path.Combine(expandDir, "manifest.jsonl")));
            foreach (var f in emls.Take(20))
            {
                var bytes = File.ReadAllBytes(f);
                Assert.Equal(Path.GetFileNameWithoutExtension(f), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());   // byte for byte
                Assert.Contains("Subject:", Encoding.UTF8.GetString(bytes));
            }
            Step($"7. `Expand-Archive` on {Path.GetFileName(pack)} (PowerShell, without Mailgrove): {emls.Length} .eml + manifest.jsonl, " +
                 "file name = SHA-256 of the content (20 checked), subject readable");

            // ------------------------------------------------------------------ 8. share gone during a run
            var bulk = Enumerable.Range(0, 100).Select(i => SeedFactory.Make("b", "INBOX", 600 + i, "old", "bulkmarker", bodyKb: 120)).ToList();
            await gm.AppendAsync(GreenMail.UserB, bulk);
            var bInboxBefore = (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"];
            settingsFile.Save(Settings(delete: true, packTarget: 2L * 1024 * 1024));    // small packs: the run uploads continuously
            var psi = AgentCli.StartInfo(dataDir, "run");
            using var running = Process.Start(psi)!;
            var stdoutTask = running.StandardOutput.ReadToEndAsync();
            var stderrTask = running.StandardError.ReadToEndAsync();
            var started = Stopwatch.StartNew();
            var packsDir = Path.Combine(share, "packs");
            var before2 = Directory.Exists(packsDir) ? Directory.GetFiles(packsDir, "*.zip", SearchOption.AllDirectories).Length : 0;
            while (!running.HasExited && started.Elapsed < TimeSpan.FromMinutes(2) &&
                   (!Directory.Exists(packsDir) || Directory.GetFiles(packsDir, "*.zip", SearchOption.AllDirectories).Length <= before2))
                await Task.Delay(10);
            Assert.False(running.HasExited, "The run had already finished before the first new archive file was uploaded (test data too small).");
            // The delete pass writes its candidates to this file before it deletes anything.
            bool DeletePassStarted() => Directory.Exists(Path.Combine(dataDir, "tmp")) && Directory.GetFiles(Path.Combine(dataDir, "tmp"), "delete-*.jsonl").Length > 0;
            RenameWithRetry(share, away);
            var beforeDeletePass = !DeletePassStarted() && !running.HasExited;
            Step($"8. Storage location renamed during the run ({Path.GetFileName(share)} -> {Path.GetFileName(away)}) after the first uploaded archive file");
            Assert.True(running.WaitForExit(TimeSpan.FromMinutes(3)), "Agent hangs");
            var goneResult = new AgentResult(running.ExitCode, await stdoutTask, await stderrTask);
            Step($"   Run ends with exit {goneResult.ExitCode}: {goneResult.All.Trim().Replace("\r", "").Replace("\n", " | ")}");
            Assert.False(Directory.Exists(share), "The old path exists again: the run started a second archive there.");
            var bInboxDuring = (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"];
            var stillThere = await MessageIdsAsync(gm, GreenMail.UserB, "INBOX");
            var goneMails = bulk.Where(s => !stillThere.Contains(BareId(s.MessageId))).ToList();
            if (beforeDeletePass)
            {
                Assert.NotEqual(0, goneResult.ExitCode);
                Assert.Equal(bInboxBefore, bInboxDuring);
                Step($"   Source unchanged: B INBOX {bInboxDuring} emails, nothing deleted (although all {bulk.Count} are old enough); the old path does not exist again");
            }
            else
            {
                Step($"   The delete pass had begun before the rename: {goneMails.Count} emails deleted, B INBOX {bInboxDuring}; the old path does not exist again");
            }
            // Whatever the moment was: a mail that left the mailbox is in an archive file of the renamed folder, byte for byte.
            var heldAway = MessageIdsInPacks(away);
            Assert.All(goneMails, s => Assert.Contains(BareId(s.MessageId), heldAway));
            Assert.Empty(AgentCli.Running());

            RenameWithRetry(away, share);
            var catchUp = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(catchUp.ExitCode == 0, "Catch-up run:\n" + catchUp.All);
            var catchDeleted = catchUp.Number(@"deleted from source: (\d+)");
            Step($"   Storage location back, next run catches up: exit 0, new {catchUp.Number(@"New: (\d+)")}, deleted {catchDeleted} (expected {bulk.Count - goneMails.Count})");
            Assert.Equal(bulk.Count - goneMails.Count, catchDeleted);
            Assert.Equal(bInboxBefore - bulk.Count, (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"]);
            Assert.Equal(bulk.Count, await AgentCli.SearchCountAsync(dataDir, "bulkmarker"));
            var verify2 = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step($"   `verify --deep` afterwards: exit {verify2.ExitCode}, {verify2.Stdout.Trim()}");
            Assert.Equal(0, verify2.ExitCode);

            // ------------------------------------------------------------------ 9. PST import
            var testData = Path.Combine(AppContext.BaseDirectory, "TestData");
            foreach (var (file, expected) in new[] { ("dist-list.pst", 0), ("example-2013.ost", 3) })
            {
                var imp = await AgentCli.RunAsync(dataDir, "import-pst", Path.Combine(testData, file), "--account", "pst-alt");
                Assert.True(imp.ExitCode == 0, $"import-pst {file}:\n{imp.All}");
                var n = imp.Number(@"New: (\d+)");
                Step($"9. `import-pst {file}`: exit 0, new {n}, duplicates {imp.Number(@"duplicates: (\d+)")} (expected {expected}); mode: without classic Outlook = rebuilt as .eml");
                Assert.Equal(expected, n);
            }
            Assert.True(await AgentCli.SearchCountAsync(dataDir, "Outlook") >= 1);

            // ------------------------------------------------------------------ 10. share replaced by an empty folder (FX1 / H1)
            var swapMails = Enumerable.Range(0, 10).Select(i => SeedFactory.Make("a", "INBOX", 700 + i, "old", "ersatzmarker")).ToList();
            await gm.AppendAsync(GreenMail.UserA, swapMails);
            settingsFile.Save(Settings(delete: false));
            var swapArchive = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(swapArchive.ExitCode == 0, "Run before the swap:\n" + swapArchive.All);
            Assert.Equal(swapMails.Count, swapArchive.Number(@"New: (\d+)"));
            var aInboxBeforeSwap = (await gm.FolderCountsAsync(GreenMail.UserA))["INBOX"];
            var oldArchiveId = File.ReadAllText(Path.Combine(share, "format.json"));
            Step($"10. {swapMails.Count} old emails created in A INBOX and archived (deleting off); A INBOX has {aInboxBeforeSwap} emails");

            Directory.Delete(share, true);                    // the same path, but an empty folder: the archive is gone
            Directory.CreateDirectory(share);
            settingsFile.Save(Settings(delete: true));
            var swapped = await AgentCli.RunAsync(dataDir, "run");
            var swappedDeleted = swapped.Number(@"deleted from source: (\d+)");
            Step($"    Storage location replaced by an empty folder (same path), deleting on: exit {swapped.ExitCode}, deleted {swappedDeleted} (expected 0)");
            Step($"    Meldung: {swapped.All.Trim().Replace("\r", "").Replace("\n", " | ")}");
            Assert.NotEqual(0, swapped.ExitCode);
            Assert.Equal(0, swappedDeleted);
            Assert.Contains("not confirmed in the storage locations", swapped.All);
            Assert.Equal(aInboxBeforeSwap, (await gm.FolderCountsAsync(GreenMail.UserA))["INBOX"]);
            Step($"    Source unchanged: A INBOX {aInboxBeforeSwap} emails, nothing deleted, although the {swapMails.Count} emails are old enough");

            var healed = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(healed.ExitCode == 0, "Run after the swap:\n" + healed.All);
            var healedDeleted = healed.Number(@"deleted from source: (\d+)");
            Step($"    Next run archives the emails again from the source and deletes only afterwards: exit 0, new {healed.Number(@"New: (\d+)")}, deleted {healedDeleted} (expected {swapMails.Count})");
            Assert.Equal(swapMails.Count, healedDeleted);
            Assert.Equal(aInboxBeforeSwap - swapMails.Count, (await gm.FolderCountsAsync(GreenMail.UserA))["INBOX"]);
            Assert.NotEqual(oldArchiveId, File.ReadAllText(Path.Combine(share, "format.json")));   // a new archive was created
            // Not only the ten: everything the mailboxes still have is in the new archive. All these mails have a Message-ID and were known to the old one.
            var inNewArchive = MessageIdsInPacks(share);
            var mailboxes = 0;
            foreach (var user in new[] { GreenMail.UserA, GreenMail.UserB })
                foreach (var folder in (await gm.FolderCountsAsync(user)).Where(f => f.Value > 0).Select(f => f.Key))
                {
                    var ids = await MessageIdsAsync(gm, user, folder);
                    mailboxes += ids.Count;
                    Assert.True(ids.IsSubsetOf(inNewArchive), $"{user}/{folder}: {ids.Count(i => !inNewArchive.Contains(i))} of {ids.Count} emails are not in the new archive");
                }
            Assert.True(mailboxes > swapMails.Count);
            Step($"    All {mailboxes} emails that the mailboxes still have are in the new archive ({inNewArchive.Count} different ones)");
            var verify3 = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step($"    `verify --deep` on the new archive: exit {verify3.ExitCode}, {verify3.Stdout.Trim()}");
            Assert.Equal(0, verify3.ExitCode);
            Assert.Equal(swapMails.Count, await AgentCli.SearchCountAsync(dataDir, "ersatzmarker"));

            // ------------------------------------------------------------------ 11. second storage target (S1)
            // A second required target joins the existing archive (over SMB loopback when available): it gets a complete copy.
            var secondRoot = share + "-zweit";
            var secondAway = secondRoot + "-weg";
            var second = Path.Combine(secondRoot, "archiv");
            foreach (var stale in new[] { secondRoot, secondAway }) TryDelete(stale);
            Directory.CreateDirectory(secondRoot);
            // The archive was re-created in step 10 during a run; the next run binds the source map to its new id and archives the
            // remaining source mails into it (known behaviour since FX1). Settle that first so step 11 counts only its own mails.
            settingsFile.Save(Settings(delete: false));
            var settle = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(settle.ExitCode == 0, "Settling run:\n" + settle.All);
            Step($"    (intermediate run after the archive change from step 10: new {settle.Number(@"New: (\d+)")}, duplicates {settle.Number(@"duplicates: (\d+)")}; the mapping binds to the new archive ID)");
            IReadOnlyList<StorageTarget> two = [Target("archiv", share, smb), Target("zweit", second, smb)];
            var twoMails = Enumerable.Range(0, 8).Select(i => SeedFactory.Make("a", "INBOX", 800 + i, "old", "zweitmarker")).ToList();
            await gm.AppendAsync(GreenMail.UserA, twoMails);
            settingsFile.Save(Settings(delete: false, storages: two));
            var joined = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(joined.ExitCode == 0, "Run with second storage location:\n" + joined.All);
            Assert.Equal(twoMails.Count, joined.Number(@"New: (\d+)"));
            string Json(string root, string name) => File.ReadAllText(Path.Combine(root, "format.json"));
            var f1 = System.Text.Json.JsonDocument.Parse(Json(share, "")).RootElement;
            var f2 = System.Text.Json.JsonDocument.Parse(Json(second, "")).RootElement;
            Assert.Equal(f1.GetProperty("archiveSetId").GetString() ?? f1.GetProperty("archiveId").GetString(), f2.GetProperty("archiveSetId").GetString());
            Assert.NotEqual(f1.GetProperty("archiveId").GetString(), f2.GetProperty("archiveId").GetString());
            var packsFirst = Directory.GetFiles(share, "*.zip", SearchOption.AllDirectories).Length;
            var packsSecond = Directory.GetFiles(second, "*.zip", SearchOption.AllDirectories).Length;
            Step($"11. Second storage location ({(smb ? "SMB loopback" : "local")}) added, {twoMails.Count} new emails: exit 0; copy 1: {packsFirst} archive file(s), copy 2: {packsSecond} archive file(s) (copied from copy 1); " +
                 "eigene archiveId, gleiche archiveSetId");
            Assert.True(packsSecond > 0);
            var verifyTwo = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step($"    `verify --deep` over both copies: exit {verifyTwo.ExitCode}, {verifyTwo.Stdout.Trim()}");
            Assert.Equal(0, verifyTwo.ExitCode);
            Assert.Contains("Problems: 0", verifyTwo.Stdout);

            // ------------------------------------------------------------------ 12. one of two targets gone during a run
            var bulk2 = Enumerable.Range(0, 100).Select(i => SeedFactory.Make("b", "INBOX", 900 + i, "old", "nachzugmarker", bodyKb: 120)).ToList();
            await gm.AppendAsync(GreenMail.UserB, bulk2);
            var bInboxBefore2 = (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"];
            settingsFile.Save(Settings(delete: true, packTarget: 2L * 1024 * 1024, storages: two));
            using var running2 = Process.Start(AgentCli.StartInfo(dataDir, "run"))!;
            var out2 = running2.StandardOutput.ReadToEndAsync();
            var err2 = running2.StandardError.ReadToEndAsync();
            var started2 = Stopwatch.StartNew();
            var secondPacks = Path.Combine(second, "packs");
            var secondBefore = Directory.Exists(secondPacks) ? Directory.GetFiles(secondPacks, "*.zip", SearchOption.AllDirectories).Length : 0;
            while (!running2.HasExited && started2.Elapsed < TimeSpan.FromMinutes(2) &&
                   (!Directory.Exists(secondPacks) || Directory.GetFiles(secondPacks, "*.zip", SearchOption.AllDirectories).Length <= secondBefore))
                await Task.Delay(10);
            Assert.False(running2.HasExited, "The run had already finished before the first new archive file reached the second target.");
            RenameWithRetry(secondRoot, secondAway);
            Step("12. Second storage location renamed during the run (after the first archive file uploaded there); the first stays reachable");
            Assert.True(running2.WaitForExit(TimeSpan.FromMinutes(3)), "Agent hangs");
            var partial = new AgentResult(running2.ExitCode, await out2, await err2);
            Step($"    Run ends with exit {partial.ExitCode}: {partial.All.Trim().Replace("\r", "").Replace("\n", " | ")}");
            Assert.False(Directory.Exists(secondRoot), "The old path of the second storage location exists again.");
            var bInboxDuring2 = (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"];
            Assert.Equal(bInboxBefore2, bInboxDuring2);
            Step($"    Source unchanged: B INBOX {bInboxDuring2} emails, nothing deleted (required location 2 did not confirm everything)");
            Assert.Empty(AgentCli.Running());

            var stillGone = await AgentCli.RunAsync(dataDir, "run");
            Assert.Equal(bInboxBefore2, (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"]);
            Step($"    Another run with the target still missing: exit {stillGone.ExitCode}, deleted {stillGone.Number(@"deleted from source: (\d+)")} (expected 0)");
            Assert.Equal(0, stillGone.Number(@"deleted from source: (\d+)"));
            Assert.False(Directory.Exists(secondRoot), "The next run created the missing storage location again.");

            RenameWithRetry(secondAway, secondRoot);
            var pulled = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(pulled.ExitCode == 0, "Pull-in run:\n" + pulled.All);
            var pulledDeleted = pulled.Number(@"deleted from source: (\d+)");
            Step($"    Target back, next run copies the rest and deletes only afterwards: exit 0, deleted {pulledDeleted} (expected {bulk2.Count})");
            Assert.Equal(bulk2.Count, pulledDeleted);
            Assert.Equal(bInboxBefore2 - bulk2.Count, (await gm.FolderCountsAsync(GreenMail.UserB))["INBOX"]);
            var verifyPulled = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step($"    `verify --deep` both copies afterwards: exit {verifyPulled.ExitCode}, {verifyPulled.Stdout.Trim()}");
            Assert.Equal(0, verifyPulled.ExitCode);
            Assert.Equal(bulk2.Count, await AgentCli.SearchCountAsync(dataDir, "nachzugmarker"));
            Assert.Empty(Directory.GetFiles(Path.Combine(dataDir, "staging", "sealed")));

            Step("Result: all steps passed.");
        }
        finally
        {
            try { gm?.Dispose(); } catch { /* best effort */ }
            try { creds.Delete(targetA); } catch { }
            try { creds.Delete(targetB); } catch { }
            foreach (var p in AgentCli.Running()) { try { p.Kill(true); } catch { } }
            if (Environment.GetEnvironmentVariable("MAILGROVE_E2E_REPORT") is { Length: > 0 } reportPath)
                File.WriteAllText(reportPath, _report.ToString(), Encoding.UTF8);
            if (keep)
            {
                Step($"MAILGROVE_E2E_KEEP=1: Daten bleiben erhalten: data={dataDir} share={share}");
            }
            else
            {
                TryDelete(share);
                TryDelete(away);
                TryDelete(share + "-zweit");
                TryDelete(share + "-zweit-weg");
                TryDelete(root);
            }
        }
    }

    private static string BareId(string? id) => (id ?? "").Trim('<', '>', ' ');

    private static async Task<HashSet<string>> MessageIdsAsync(GreenMail gm, string user, string folder)
    {
        using var client = await gm.ConnectAsync(user);
        var f = await gm.EnsureFolderAsync(client, folder);
        await f.OpenAsync(FolderAccess.ReadOnly);
        var ids = f.Count == 0 ? [] : (await f.FetchAsync(0, -1, MessageSummaryItems.Envelope)).Select(m => BareId(m.Envelope?.MessageId)).ToHashSet();
        await client.DisconnectAsync(true);
        return ids;
    }

    /// <summary>The Message-IDs of all mails in the archive files of a storage location; the content of every entry must match its name (SHA-256).</summary>
    private static HashSet<string> MessageIdsInPacks(string location)
    {
        var ids = new HashSet<string>();
        foreach (var pack in Directory.GetFiles(Path.Combine(location, "packs"), "*.zip", SearchOption.AllDirectories))
        {
            using var zip = ZipFile.OpenRead(pack);
            foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".eml", StringComparison.Ordinal)))
            {
                using var ms = new MemoryStream();
                using (var s = entry.Open()) s.CopyTo(ms);
                Assert.Equal(Path.GetFileNameWithoutExtension(entry.Name), Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant());
                ms.Position = 0;
                ids.Add(BareId(MimeKit.MimeMessage.Load(ms).MessageId));
            }
        }
        return ids;
    }

    private static void RenameWithRetry(string from, string to)
    {
        // The agent may hold a handle on a file inside the folder for a moment (upload in progress): retry.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { Directory.Move(from, to); return; }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(20); }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline) { Thread.Sleep(20); }
        }
    }

    private static void TryDelete(string path)
    {
        for (var i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); return; }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
