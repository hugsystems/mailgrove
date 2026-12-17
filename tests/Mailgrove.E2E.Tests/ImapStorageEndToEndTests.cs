using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Sources.Credentials;
using Mailgrove.Store;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.E2E.Tests;

/// <summary>
/// Package A3, end to end with a real IMAP server (GreenMail in Docker): the archive has a local target and an IMAP target.
/// The real agent exe archives from one GreenMail user and writes to another one (the "NAS").
/// </summary>
[Collection("agent-e2e")]
public sealed class ImapStorageEndToEndTests(ITestOutputHelper output)
{
    private const string Account = "buero";
    private const string AccountName = "Büro Müller";

    private void Step(string text) => output.WriteLine(text);

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static int MapLines(string dataDir)
    {
        var dir = Path.Combine(dataDir, "imap");
        if (!Directory.Exists(dir)) return 0;
        return Directory.GetFiles(dir, "map.jsonl", SearchOption.AllDirectories)
            .Sum(f => File.ReadLines(f).Count(l => l.Length > 0 && !l.Contains("\"gone\"")));
    }

    private static int CopiesBelow(Dictionary<string, int> counts, string prefix) =>
        counts.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(kv => kv.Value);

    /// <summary>Everything under Mailgrove/ on the target user: folder → (hash behind our header, header hash, INTERNALDATE, \Seen).</summary>
    private static async Task<Dictionary<string, List<(string ContentSha, string? HeaderSha, DateTimeOffset Date, bool Seen, byte[] Bytes)>>> ReadTargetAsync(
        GreenMail gm, string user)
    {
        using var c = await gm.ConnectAsync(user);
        var result = new Dictionary<string, List<(string, string?, DateTimeOffset, bool, byte[])>>(StringComparer.Ordinal);
        async Task Walk(IMailFolder folder, string path, string? onlyBelow = null)
        {
            foreach (var sub in await folder.GetSubfoldersAsync(false))
            {
                if (onlyBelow is not null && sub.Name != onlyBelow) continue;
                var p = path.Length == 0 ? sub.Name : path + "/" + sub.Name;
                if (p != "Mailgrove" && !sub.Attributes.HasFlag(FolderAttributes.NoSelect))
                {
                    await sub.OpenAsync(FolderAccess.ReadOnly);
                    var list = new List<(string, string?, DateTimeOffset, bool, byte[])>();
                    if (sub.Count > 0)
                    {
                        var all = await sub.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate | MessageSummaryItems.Flags);
                        foreach (var s in all)
                        {
                            using var stream = await sub.GetStreamAsync(s.UniqueId);
                            using var ms = new MemoryStream();
                            await stream.CopyToAsync(ms);
                            var data = ms.ToArray();
                            Assert.True(ImapRaw.TryReadHashHeader(data, out var headerSha, out var offset), $"{p}: Header X-Mailgrove-Sha256 fehlt");
                            list.Add((Sha(data[offset..]), headerSha, s.InternalDate ?? default, s.Flags!.Value.HasFlag(MessageFlags.Seen), data));
                        }
                    }
                    await sub.CloseAsync();
                    result[p] = list;
                }
                await Walk(sub, p);
            }
        }
        // Only the archive's own tree: the rest of the mailbox (INBOX, …) is not ours.
        var root = c.GetFolder(c.PersonalNamespaces[0]);
        var top = (await root.GetSubfoldersAsync(false)).FirstOrDefault(f => f.Name == "Mailgrove");
        if (top is not null)
        {
            result["Mailgrove"] = [];
            await Walk(root, "", onlyBelow: "Mailgrove");
        }
        await c.DisconnectAsync(true);
        return result;
    }

    [DockerFact]
    public async Task ImapTarget_FiftyMails_LocalAndImap_SyncCancelResume_VerifyDeepPerTarget_DedupOnSecondRun()
    {
        var root = Path.Combine(Path.GetTempPath(), "mg-a3-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(root, "data");
        var archive = Path.Combine(root, "archiv-lokal");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(archive);
        var credSource = "Mailgrove-E2E/" + Guid.NewGuid().ToString("N")[..8] + "-quelle";
        var credNas = "Mailgrove-E2E/" + Guid.NewGuid().ToString("N")[..8] + "-nas";
        var creds = new WindowsCredentialStore();
        GreenMail? gm = null;
        try
        {
            gm = await GreenMail.StartAsync();
            creds.Write(credSource, GreenMail.UserA, gm.PasswordA);
            creds.Write(credNas, GreenMail.UserB, gm.PasswordB);

            // ---- seed: 50 different mails (umlauts in subject/body/folder names, every 7th with a 20 KB attachment) + one of them in a second folder
            var seeds = new List<Seed>();
            for (var i = 0; i < 20; i++) seeds.Add(SeedFactory.Make(Account, "INBOX", i, i % 4 == 0 ? "old" : "recent"));
            for (var i = 0; i < 15; i++) seeds.Add(SeedFactory.Make(Account, "Rechnungen", 100 + i, "mid"));
            for (var i = 0; i < 10; i++) seeds.Add(SeedFactory.Make(Account, "Projekte/Dachbau", 200 + i, "recent"));
            for (var i = 0; i < 5; i++) seeds.Add(SeedFactory.Make(Account, "März", 300 + i, "old"));
            seeds.Add(seeds[0] with { Folder = "Rechnungen" });
            await gm.AppendAsync(GreenMail.UserA, seeds);
            var unique = seeds.Select(s => Sha(s.Raw)).Distinct().Count();
            Assert.Equal(50, unique);
            Assert.Equal(51, seeds.Count);
            Step($"Source: {seeds.Count} emails ({unique} distinct), {seeds.Count(s => s.Attachment)} with attachment, folders INBOX, Rechnungen, Projekte/Dachbau, März");

            AppSettings Settings(bool withImap) => new()
            {
                LocalDataDir = dataDir,
                PstImport = PstImportMode.Reconstruct,
                Storages = withImap
                    ?
                    [
                        new StorageTarget { Id = "lokal", DisplayName = "lokal", Kind = StorageKind.LocalFolder, Path = archive },
                        StorageTarget.CreateImap("imap", "imap", "127.0.0.1", credNas, port: gm.ImapPort, ssl: false, required: true),
                    ]
                    : [new StorageTarget { Id = "lokal", DisplayName = "lokal", Kind = StorageKind.LocalFolder, Path = archive }],
                Accounts =
                [
                    new AccountSettings
                    {
                        Id = Account, DisplayName = AccountName, Kind = SourceKind.Imap, ImapHost = "127.0.0.1", ImapPort = gm.ImapPort, ImapSsl = false,
                        CredentialTarget = credSource,
                    },
                ],
            };
            var settingsFile = new SettingsService(Path.Combine(dataDir, "settings.json"));
            settingsFile.Save(Settings(withImap: false));

            // ---- 1. archive to the local target only
            var run1 = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(run1.ExitCode == 0, run1.All);
            Step($"1. run (local only): new {run1.Number(@"New: (\d+)")}, duplicates {run1.Number(@"duplicates: (\d+)")}");
            Assert.Equal(50, run1.Number(@"New: (\d+)"));
            Assert.Equal(1, run1.Number(@"duplicates: (\d+)"));

            // ---- 2. add the IMAP target (settings.json, like the app saves it)
            settingsFile.Save(Settings(withImap: true));
            Assert.Empty(StorageValidation.ValidateSet(settingsFile.Load().Storages));
            var status0 = await AgentCli.RunAsync(dataDir, "status");
            var line0 = status0.Stdout.Split('\n').First(l => l.StartsWith("Storage locations:")).Trim();
            Step("2. status vorher: " + line0);
            Assert.Contains("imap: 0 of 51 emails, 51 emails missing", line0);

            // ---- 3. dry run writes nothing
            var dry = await AgentCli.RunAsync(dataDir, "sync", "--storage", "imap", "--dry-run");
            Step($"3. sync --dry-run: exit {dry.ExitCode}: {dry.Stdout.Split('\n').FirstOrDefault(l => l.Contains("missing"))?.Trim()}");
            Assert.True(dry.ExitCode == 0, dry.All);
            Assert.Contains("imap: 51 emails missing", dry.Stdout);
            Assert.Empty(await ReadTargetAsync(gm, GreenMail.UserB));
            Assert.False(Directory.Exists(Path.Combine(dataDir, "imap")) && MapLines(dataDir) > 0);

            // ---- 4. sync, cancelled in the middle
            var psi = AgentCli.StartInfo(dataDir, "sync", "--storage", "imap");
            psi.Environment["MAILGROVE_SYNC_PACK_DELAY_MS"] = "200";
            int copiesAfterCancel;
            using (var p = System.Diagnostics.Process.Start(psi)!)
            {
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                var deadline = DateTime.UtcNow.AddMinutes(2);
                while (MapLines(dataDir) < 10 && !p.HasExited && DateTime.UtcNow < deadline) await Task.Delay(100);
                CancelRequest.Request(dataDir);
                Assert.True(p.WaitForExit(60_000), "Agent did not react to the cancellation.");
                var o = await stdout;
                var e = await stderr;
                copiesAfterCancel = CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/");
                Step($"4. sync cancelled: exit {p.ExitCode}, {copiesAfterCancel} of 51 emails on the server, {MapLines(dataDir)} in the local state");
                Assert.True(p.ExitCode == 130, o + e);
                Assert.Contains("resume", e);
            }
            Assert.InRange(copiesAfterCancel, 10, 50);
            var mappedAfterCancel = MapLines(dataDir);
            Assert.InRange(mappedAfterCancel, copiesAfterCancel - 1, copiesAfterCancel);   // at most the mail in flight is not recorded
            var history = new RunHistory(dataDir).ReadLast(5);
            Assert.Equal("sync", history[^1].Kind);
            Assert.Equal(RunState.Cancelled, history[^1].State);

            // ---- 5. resume: only the rest, nothing twice
            var resume = await AgentCli.RunAsync(dataDir, "sync", "--storage", "imap");
            Step("5. sync resumed: exit " + resume.ExitCode + ": " + resume.Stdout.Split('\n').FirstOrDefault(l => l.Contains("copied"))?.Trim());
            Assert.True(resume.ExitCode == 0, resume.All);
            Assert.Equal(51 - mappedAfterCancel, resume.Number(@"(\d+) of \d+ emails copied"));
            var countsAfter = await gm.FolderCountsAsync(GreenMail.UserB);
            Assert.Equal(51, CopiesBelow(countsAfter, "Mailgrove/"));
            Assert.Equal(51, MapLines(dataDir));
            var third = await AgentCli.RunAsync(dataDir, "sync", "--storage", "imap");
            Assert.Contains("complete, nothing to copy", third.Stdout);

            // ---- 6. folder structure, date, flag, content on the server
            var server = await ReadTargetAsync(gm, GreenMail.UserB);
            var prefix = $"Mailgrove/{AccountName}/";
            Step("6. Folders on the server: " + string.Join(", ", server.Keys.Where(k => k.Count(ch => ch == '/') >= 2).Select(k => $"{k[prefix.Length..]} ({server[k].Count})")));
            var expectedFolders = seeds.GroupBy(s => s.Folder).ToDictionary(g => prefix + g.Key, g => g.ToList());
            foreach (var (folder, expected) in expectedFolders)
            {
                Assert.True(server.TryGetValue(folder, out var found), "Folder missing: " + folder);
                Assert.Equal(expected.Count, found!.Count);
                Assert.Equal(expected.Select(s => Sha(s.Raw)).OrderBy(x => x), found.Select(f => f.ContentSha).OrderBy(x => x));   // byte-identical to the originals
                Assert.All(found, f => Assert.Equal(f.ContentSha, f.HeaderSha));                                                     // header = hash of the original
                Assert.All(found, f => Assert.True(f.Seen));
                foreach (var s in expected)
                {
                    var f = found.Single(x => x.ContentSha == Sha(s.Raw));
                    Assert.Equal(s.Date.ToUniversalTime(), f.Date.ToUniversalTime());
                }
            }
            // nothing else below Mailgrove/ holds mails
            Assert.Equal(51, server.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(kv => kv.Value.Count));
            Step($"   Content: {seeds.Count} emails byte-identical to the original, date (INTERNALDATE) and read flag match, header X-Mailgrove-Sha256 = hash of the original");

            // ---- 7. verify --deep per target
            var verify = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Step("7. verify --deep: exit " + verify.ExitCode + ": " + verify.Stdout.Split('\n')[0].Trim());
            Assert.True(verify.ExitCode == 0, verify.All);
            Assert.Matches(@"lokal: \d+ archive files?, 50 emails, ok", verify.Stdout);
            Assert.Contains("imap: 4 folders, 51 emails, ok", verify.Stdout);
            Assert.Contains("distinct: 50 emails", verify.Stdout);
            Assert.Contains("Problems: 0", verify.Stdout);

            // ---- 8. second run: known mails are not written again (dedup), a new mail and a known mail in a new folder are
            var fresh = SeedFactory.Make(Account, "INBOX", 900, "recent");
            var known = seeds[3] with { Folder = "Dublette" };
            await gm.AppendAsync(GreenMail.UserA, [fresh, known]);
            var run2 = await AgentCli.RunAsync(dataDir, "run");
            Assert.True(run2.ExitCode == 0, run2.All);
            Step($"8. second run: new {run2.Number(@"New: (\d+)")}, duplicates {run2.Number(@"duplicates: (\d+)")}");
            Assert.Equal(1, run2.Number(@"New: (\d+)"));
            Assert.Equal(1, run2.Number(@"duplicates: (\d+)"));
            var counts2 = await gm.FolderCountsAsync(GreenMail.UserB);
            Assert.Equal(21, counts2[prefix + "INBOX"]);                                   // 20 + the new one, the old 20 not again
            Assert.Equal(1, counts2[prefix + "Dublette"]);                                 // the known mail gets its new location
            Assert.Equal(16, counts2[prefix + "Rechnungen"]);
            Assert.Equal(53, CopiesBelow(counts2, "Mailgrove/"));
            var run3 = await AgentCli.RunAsync(dataDir, "run");
            Assert.Equal(0, run3.Number(@"New: (\d+)"));
            Assert.Equal(53, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
            Step("   Folder INBOX 21 (20 old ones not again), duplicate 1, 53 copies in total; third run changes nothing");

            // ---- 9. local state lost: the server is asked (header search), nothing is written twice
            Directory.Delete(Path.Combine(dataDir, "imap"), true);
            var rebuilt = await AgentCli.RunAsync(dataDir, "sync", "--storage", "imap");
            Step("9. local state deleted, sync: " + rebuilt.Stdout.Split('\n').FirstOrDefault(l => l.Contains("copied"))?.Trim());
            Assert.True(rebuilt.ExitCode == 0, rebuilt.All);
            Assert.Contains("53 of 53 emails copied (0 B)", rebuilt.Stdout);          // all found on the server, no byte sent
            Assert.Equal(53, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
            Assert.Equal(53, MapLines(dataDir));

            // ---- 10. a mail removed on the server is noticed and written again
            using (var c = await gm.ConnectAsync(GreenMail.UserB))
            {
                var f = await c.GetFolder(c.PersonalNamespaces[0]).GetSubfolderAsync("Mailgrove");
                var inbox = await (await f.GetSubfolderAsync(AccountName)).GetSubfolderAsync("INBOX");
                await inbox.OpenAsync(FolderAccess.ReadWrite);
                await inbox.AddFlagsAsync(0, MessageFlags.Deleted, true);
                await inbox.ExpungeAsync();
                await inbox.CloseAsync();
                await c.DisconnectAsync(true);
            }
            var broken = await AgentCli.RunAsync(dataDir, "verify");
            Step("10. email deleted on the server, verify: exit " + broken.ExitCode + ": " + broken.All.Split('\n').FirstOrDefault(l => l.Contains("Problem:"))?.Trim());
            Assert.Equal(1, broken.ExitCode);
            Assert.Contains("no longer on the server", broken.All);
            var repair = await AgentCli.RunAsync(dataDir, "sync", "--storage", "imap");
            Assert.True(repair.ExitCode == 0, repair.All);
            Assert.Contains("1 of 1 email copied", repair.Stdout);
            Assert.Equal(53, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
            var again = await AgentCli.RunAsync(dataDir, "verify", "--deep");
            Assert.True(again.ExitCode == 0, again.All);
            Assert.Contains("imap: 5 folders, 53 emails, ok", again.Stdout);
            Step("    sync schreibt sie erneut, verify --deep ist wieder ok");
        }
        finally
        {
            try { gm?.Dispose(); } catch { /* best effort */ }
            try { creds.Delete(credSource); } catch { }
            try { creds.Delete(credNas); } catch { }
            foreach (var p in AgentCli.Running()) { try { p.Kill(true); } catch { } }
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------------------------------------------------------------------------

    private static byte[] MakeMsg(string subject)
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max Müller"), subject, draft: false)
        {
            BodyText = "Hello from the MSG, size 5",
            SentOn = new DateTime(2026, 3, 12, 10, 0, 0, DateTimeKind.Utc),
        };
        email.Recipients.AddTo("anna@example.test", "Anna Ärger");
        email.Attachments.Add(new MemoryStream(Enumerable.Range(0, 4000).Select(i => (byte)(i * 13)).ToArray()), "größe.bin");
        using var ms = new MemoryStream();
        email.Save(ms);
        return ms.ToArray();
    }

    private static MessageEnvelope Envelope(string folder, string id, MessageFormat format, string subject, DateTimeOffset date, long size) => new()
    {
        AccountId = Account, FolderPath = folder, Source = SourceKind.Imap, SourceItemId = id, Format = format,
        Subject = subject, From = "a@example.org", To = ["b@example.org"], Date = date, Size = size,
    };

    [DockerFact]
    public async Task ImapTarget_InProcess_MsgIsConverted_DurabilityNeedsTheServer_BadLoginAndOutageDoNotFailTheFlush()
    {
        var root = Path.Combine(Path.GetTempPath(), "mg-a3-store-" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(root, "data");
        var archive = Path.Combine(root, "archiv");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(archive);
        GreenMail? gm = null;
        try
        {
            gm = await GreenMail.StartAsync();
            var password = gm.PasswordB;
            ImapStoreOptions Options(Func<(string, string)?>? credentials = null, int? port = null) =>
                new("127.0.0.1", port ?? gm.ImapPort, false, null, "Mailgrove", credentials ?? (() => (GreenMail.UserB, password)));
            ReplicatedArchiveStore Store(ImapStoreOptions o, bool required = true) => new(
                [new StoreTarget("lokal", "lokal", archive, true), new StoreTarget("nas", "nas", "imap://test", required, o)],
                dataDir, 1_000_000, "T", accountNames: _ => AccountName);

            // ---- .eml and .msg
            var eml = SeedFactory.Make(Account, "INBOX", 1, "mid");
            var msg = MakeMsg("Grüße MSG");
            var msgDate = new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero);
            string emlSha = Sha(eml.Raw), msgSha = Sha(msg);
            await using (var store = Store(Options()))
            {
                await store.PutAsync(Envelope("INBOX", "1", MessageFormat.Eml, eml.Subject, eml.Date, eml.Raw.Length), new MemoryStream(eml.Raw), default);
                await store.PutAsync(Envelope("Projekte/Süd", "2", MessageFormat.Msg, "Grüße MSG", msgDate, msg.Length), new MemoryStream(msg), default);
                await store.FlushAsync(default);
                Assert.Null(store.LastFlushError);
                Assert.Empty(store.LastFlushWarnings);
                Assert.True(store.LastFlushTargets.All(t => t.Ok), string.Join("; ", store.LastFlushTargets.Select(t => t.Error)));
                Assert.True(await store.IsDurableAsync(emlSha, default));
                Assert.True(await store.IsDurableAsync(msgSha, default));
                var confirmed = await store.VerifyDurableOnShareAsync([emlSha, msgSha], default);
                Assert.Equal(2, confirmed.Count);
            }

            var server = await ReadTargetAsync(gm, GreenMail.UserB);
            var prefix = $"Mailgrove/{AccountName}/";
            Assert.True(server.ContainsKey(prefix + "INBOX") && server.ContainsKey(prefix + "Projekte/Süd"), string.Join(", ", server.Keys));
            var emlCopy = Assert.Single(server[prefix + "INBOX"]);
            Assert.Equal(emlSha, emlCopy.ContentSha);                       // .eml: byte-identical
            Assert.Equal(eml.Date.ToUniversalTime(), emlCopy.Date.ToUniversalTime());
            var msgCopy = Assert.Single(server[prefix + "Projekte/Süd"]);
            Assert.Equal(msgSha, msgCopy.HeaderSha);                        // the header names the hash of the original .msg
            Assert.NotEqual(msgSha, msgCopy.ContentSha);                    // the content is the MIME conversion
            Assert.Equal(msgDate, msgCopy.Date.ToUniversalTime());
            var parsed = MimeMessage.Load(new MemoryStream(msgCopy.Bytes));
            Assert.Equal("Grüße MSG", parsed.Subject);
            Assert.Contains("Hello from the MSG", parsed.TextBody);
            Assert.Equal("größe.bin", parsed.Attachments.OfType<MimePart>().Single().FileName);
            Assert.Equal("msgreader", parsed.Headers["X-Mailgrove-Conversion"]);
            Step("A. .eml byte-identical, .msg as MIME (msgreader) with attachment, header names the hash of the original .msg");

            // ---- a new process (lost state is irrelevant, the map is on disk): nothing is written again
            await using (var store = Store(Options()))
            {
                await store.FlushAsync(default);
                Assert.Equal(2, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
            }

            // ---- the same .msg after the local state is gone: found on the server by its header, not written twice
            Directory.Delete(Path.Combine(dataDir, "imap"), true);
            await using (var store = Store(Options()))
            {
                var sync = await store.SyncAsync(new SyncOptions { TargetId = "nas" }, null, default);
                Assert.True(sync.Ok, string.Join("; ", sync.Targets.Select(t => t.Error ?? string.Join(",", t.Failed))));
                Assert.Equal(2, sync.Targets.Single().PacksCopied);
                Assert.Equal(0, sync.Targets.Single().BytesCopied);
                Assert.Equal(2, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
            }
            Step("B. local state gone: both emails are recognised on the server by header, nothing duplicated");

            // ---- the mail disappears on the server: not durable any more, flush writes it again
            using (var c = await gm.ConnectAsync(GreenMail.UserB))
            {
                var inbox = await (await (await c.GetFolder(c.PersonalNamespaces[0]).GetSubfolderAsync("Mailgrove")).GetSubfolderAsync(AccountName)).GetSubfolderAsync("INBOX");
                await inbox.OpenAsync(FolderAccess.ReadWrite);
                await inbox.AddFlagsAsync(0, MessageFlags.Deleted, true);
                await inbox.ExpungeAsync();
                await inbox.CloseAsync();
                await c.DisconnectAsync(true);
            }
            await using (var store = Store(Options()))
            {
                var confirmed = await store.VerifyDurableOnShareAsync([emlSha, msgSha], default);
                Assert.Equal([msgSha], confirmed.ToArray());                // the deleted one is not confirmed: no delete in the source
                Assert.False(await store.IsDurableAsync(emlSha, default));  // the mapping was dropped
                await store.FlushAsync(default);
                Assert.Equal(2, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
                Assert.True(await store.IsDurableAsync(emlSha, default));
            }
            Step("C. email deleted on the server: VerifyDurableOnShare does not confirm it, the next flush writes it again");

            // ---- wrong password: the flush does not fail (the local target has the data), the required IMAP target does not confirm
            var extra = SeedFactory.Make(Account, "INBOX", 2, "mid");
            var extraSha = Sha(extra.Raw);
            const string wrongPassword = "pw-wrong-9f3a71";   // throw-away value: the login must fail against the local GreenMail container (gitleaks:allow)
            await using (var store = Store(Options(() => (GreenMail.UserB, wrongPassword))))
            {
                await store.PutAsync(Envelope("INBOX", "3", MessageFormat.Eml, extra.Subject, extra.Date, extra.Raw.Length), new MemoryStream(extra.Raw), default);
                await store.FlushAsync(default);
                Assert.Null(store.LastFlushError);
                var warning = Assert.Single(store.LastFlushWarnings);
                Assert.Contains("ign-in", warning);
                Assert.DoesNotContain(wrongPassword, warning, StringComparison.Ordinal);   // never the password
                Assert.False(await store.IsDurableAsync(extraSha, default));          // required target without it: no deleting in the source
                Assert.Empty(await store.VerifyDurableOnShareAsync([extraSha], default));
            }
            // an optional IMAP target that is down does not hold anything back
            await using (var store = Store(Options(port: Docker.FreePort()), required: false))
            {
                await store.PutAsync(Envelope("INBOX", "3", MessageFormat.Eml, extra.Subject, extra.Date, extra.Raw.Length), new MemoryStream(extra.Raw), default);
                await store.FlushAsync(default);
                Assert.Null(store.LastFlushError);
                Assert.Contains(store.LastFlushWarnings, w => w.Contains("not reachable") || w.Contains("connection"));
                Assert.True(await store.IsDurableAsync(extraSha, default));
                var states = await store.GetCopyStatesAsync(default);
                var nas = states.Single(s => s.Target.Id == "nas");
                Assert.False(nas.Reachable);
            }
            // back with the right password: the missing mail arrives
            await using (var store = Store(Options()))
            {
                var sync = await store.SyncAsync(new SyncOptions { TargetId = "nas" }, null, default);
                Assert.True(sync.Ok, string.Join("; ", sync.Targets.Select(t => t.Error ?? string.Join(",", t.Failed))));
                Assert.Equal(1, sync.Targets.Single().PacksCopied);
                var report = await store.VerifyPerTargetAsync(deep: true, default);
                Assert.True(report.Ok, string.Join("; ", report.Targets.SelectMany(t => t.Problems)));
                Assert.Equal(3, report.UniqueMessages);
                Assert.Equal(3, CopiesBelow(await gm.FolderCountsAsync(GreenMail.UserB), "Mailgrove/"));
            }
            Step("D. wrong password/outage: flush stays green, required IMAP does not confirm, optional one blocks nothing; afterwards sync catches up");

            // ---- the folder is recreated on the server (UIDVALIDITY changes): reported, repaired by the next sync
            using (var c = await gm.ConnectAsync(GreenMail.UserB))
            {
                var parent = await (await c.GetFolder(c.PersonalNamespaces[0]).GetSubfolderAsync("Mailgrove")).GetSubfolderAsync(AccountName);
                var projects = await (await parent.GetSubfolderAsync("Projekte")).GetSubfolderAsync("Süd");
                await projects.DeleteAsync();
                await c.DisconnectAsync(true);
            }
            await using (var store = Store(Options()))
            {
                var report = await store.VerifyPerTargetAsync(deep: false, default);
                Assert.False(report.Ok);
                Assert.Contains(report.Targets.Single(t => t.Target.Id == "nas").Problems, p => p.Contains("folder") || p.Contains("UIDVALIDITY"));
                var sync = await store.SyncAsync(new SyncOptions { TargetId = "nas" }, null, default);
                Assert.True(sync.Ok, string.Join("; ", sync.Targets.Select(t => t.Error ?? string.Join(",", t.Failed))));
                Assert.True((await store.VerifyPerTargetAsync(deep: true, default)).Ok);
            }
            Step("E. folder recreated on the server: verify reports it, sync writes it again");
        }
        finally
        {
            try { gm?.Dispose(); } catch { /* best effort */ }
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
