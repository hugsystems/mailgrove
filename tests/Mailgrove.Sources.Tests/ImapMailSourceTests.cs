using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Sources.Imap;
using MailKit;
using MimeKit;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>IMAP source against a local GreenMail container. Skipped (not failed) without Docker.</summary>
[Collection("greenmail")]
public sealed class ImapMailSourceTests
{
    private readonly GreenMailFixture _fx;

    public ImapMailSourceTests(GreenMailFixture fx) => _fx = fx;

    private static string UniqueFolder(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private async Task<string> SeedAsync(string prefix, params MimeMessage[] messages)
    {
        var name = UniqueFolder(prefix);
        using var c = await _fx.ConnectAsync();
        var folder = await _fx.CreateFolderAsync(c, name);
        await folder.OpenAsync(FolderAccess.ReadWrite);
        foreach (var m in messages)
            await folder.AppendAsync(m, MessageFlags.None);
        await c.DisconnectAsync(true);
        return name;
    }

    private static SourceFilter OnlyFolder(string folder, IEnumerable<string> allOtherFolders) =>
        new() { ExcludedFolders = allOtherFolders.Where(f => f != folder).ToList() };

    /// <summary>Exclude everything except the test's own folder so tests stay independent of each other.</summary>
    private async Task<SourceFilter> FilterFor(string ownFolder)
    {
        using var c = await _fx.ConnectAsync();
        var root = c.GetFolder(c.PersonalNamespaces[0]);
        var all = (await root.GetSubfoldersAsync(false)).Select(f => f.FullName).ToList();
        await c.DisconnectAsync(true);
        return OnlyFolder(ownFolder, all);
    }

    [DockerFact]
    public async Task FirstRun_ReadsAllMessages_WithEnvelopeAndRawContent()
    {
        var folder = await SeedAsync("first-",
            GreenMailFixture.MakeMessage("Rechnung März", "Hallo 1"),
            GreenMailFixture.MakeMessage("Angebot", "Hallo 2"),
            GreenMailFixture.MakeMessage("Ümlaut Betreff äöü", "Hallo 3"));
        var (factory, _) = _fx.NewAccount();
        var source = factory.Create(batchSize: 2);

        var items = await source.ReadAllAsync(null, await FilterFor(folder));

        Assert.Equal(3, items.Count);
        Assert.All(items, i =>
        {
            Assert.Equal("imap-test", i.Envelope.AccountId);
            Assert.Equal(folder, i.Envelope.FolderPath);
            Assert.Equal(SourceKind.Imap, i.Envelope.Source);
            Assert.Equal(MessageFormat.Eml, i.Envelope.Format);
            Assert.Matches(@"^\d+:\d+$", i.Envelope.SourceItemId);
            Assert.NotNull(i.Envelope.MessageIdHeader);
        });
        Assert.Equal(["Rechnung März", "Angebot", "Ümlaut Betreff äöü"], items.Select(i => i.Envelope.Subject).ToArray());
        Assert.Equal("Max Muster <max@example.test>", items[0].Envelope.From);

        // Raw message must be parseable and carry the original subject/body.
        using var parsed = new MemoryStream(items[0].Content);
        var mime = await MimeMessage.LoadAsync(parsed);
        Assert.Equal("Rechnung März", mime.Subject);
        Assert.Contains("Hallo 1", mime.TextBody);

        // Cursor reflects the folder with UIDVALIDITY and the last UID.
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(source.CurrentCursor.State)!;
        Assert.Equal(3u, state[folder].GetProperty("lastUid").GetUInt32());
        Assert.True(state[folder].GetProperty("uidValidity").GetUInt32() > 0);
    }

    [DockerFact]
    public async Task Incremental_SecondRunWithCursor_OnlyNewMessages()
    {
        var folder = await SeedAsync("incr-",
            GreenMailFixture.MakeMessage("Alt 1", "a"), GreenMailFixture.MakeMessage("Alt 2", "b"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);

        var first = factory.Create();
        Assert.Equal(2, (await first.EnvelopesAsync(null, filter)).Count);
        var cursor = first.CurrentCursor;

        // Nothing new.
        var second = factory.Create();
        Assert.Empty(await second.EnvelopesAsync(cursor, filter));
        Assert.Equal(cursor.State, second.CurrentCursor.State);

        // One new message.
        using (var c = await _fx.ConnectAsync())
        {
            var f = await c.GetFolderAsync(folder);
            await f.OpenAsync(FolderAccess.ReadWrite);
            await f.AppendAsync(GreenMailFixture.MakeMessage("Neu 3", "c"), MessageFlags.None);
            await c.DisconnectAsync(true);
        }
        var third = factory.Create();
        var added = await third.EnvelopesAsync(second.CurrentCursor, filter);
        Assert.Equal(["Neu 3"], added.Select(e => e.Subject).ToArray());
    }

    [DockerFact]
    public async Task UidValidityChange_RereadsFolderCompletely()
    {
        var folder = await SeedAsync("uidv-",
            GreenMailFixture.MakeMessage("M1", "a"), GreenMailFixture.MakeMessage("M2", "b"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);

        var first = factory.Create();
        await first.EnvelopesAsync(null, filter);
        var realState = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(first.CurrentCursor.State)!;
        var realValidity = realState[folder].GetProperty("uidValidity").GetUInt32();

        // Same validity + lastUid at the end: nothing to read.
        Assert.Empty(await factory.Create().EnvelopesAsync(first.CurrentCursor, filter));

        // Cursor written under a different UIDVALIDITY (as after a server-side mailbox rebuild): everything again.
        var staleState = new Dictionary<string, ImapFolderCursor> { [folder] = new(realValidity + 1, 999) };
        var stale = new SourceCursor("imap-test", JsonSerializer.Serialize(staleState));
        var source = factory.Create();
        var reread = await source.EnvelopesAsync(stale, filter);

        Assert.Equal(2, reread.Count);
        var after = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(source.CurrentCursor.State)!;
        Assert.Equal(realValidity, after[folder].GetProperty("uidValidity").GetUInt32());
    }

    [DockerFact]
    public async Task OlderThan_FiltersByDate_AndCursorDoesNotSkipYoungMessages()
    {
        // UID1 young, UID2 old: with the filter only UID2 qualifies, but UID1 must still be picked up later.
        var name = UniqueFolder("older-");
        using (var c = await _fx.ConnectAsync())
        {
            var f = await _fx.CreateFolderAsync(c, name);
            await f.OpenAsync(FolderAccess.ReadWrite);
            await f.AppendAsync(GreenMailFixture.MakeMessage("Jung", "y"), MessageFlags.None, DateTimeOffset.UtcNow);
            await f.AppendAsync(GreenMailFixture.MakeMessage("Alt", "o"), MessageFlags.None, new DateTimeOffset(2020, 1, 15, 8, 0, 0, TimeSpan.Zero));
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(name);
        var limited = filter with { OlderThan = DateTimeOffset.UtcNow.AddDays(-365) };

        var source = factory.Create();
        var old = await source.EnvelopesAsync(null, limited);
        Assert.Equal(["Alt"], old.Select(e => e.Subject).ToArray());

        // Cursor must not have jumped over the skipped young message (UID 1).
        var next = factory.Create();
        var all = await next.EnvelopesAsync(source.CurrentCursor, filter);
        Assert.Contains("Jung", all.Select(e => e.Subject));
    }

    [DockerFact]
    public async Task ExcludedFolders_AreNotRead()
    {
        var keep = await SeedAsync("keep-", GreenMailFixture.MakeMessage("Behalten", "k"));
        var skip = await SeedAsync("skip-", GreenMailFixture.MakeMessage("Ausgeschlossen", "s"));
        var (factory, _) = _fx.NewAccount();
        var filter = (await FilterFor(keep)) with { };
        // FilterFor(keep) already excludes skip; verify exclusion explicitly.
        Assert.Contains(skip, filter.ExcludedFolders);

        var items = await factory.Create().EnvelopesAsync(null, filter);
        Assert.Equal(["Behalten"], items.Select(e => e.Subject).ToArray());
    }

    [DockerFact]
    public async Task Delete_Permanent_RemovesOnlyRequestedMessages()
    {
        var folder = await SeedAsync("del-",
            GreenMailFixture.MakeMessage("Bleibt", "1"),
            GreenMailFixture.MakeMessage("Weg", "2"),
            GreenMailFixture.MakeMessage("Bleibt auch", "3"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);

        var source = factory.Create();
        var items = await source.EnvelopesAsync(null, filter);
        var victim = items.Single(e => e.Subject == "Weg");

        await ((IDeletableSource)source).DeleteAsync([victim], permanent: true, CancellationToken.None);

        var remaining = await factory.Create().EnvelopesAsync(null, filter);
        Assert.Equal(["Bleibt", "Bleibt auch"], remaining.Select(e => e.Subject).ToArray());
    }

    [DockerFact]
    public async Task Delete_NotPermanent_MovesToTrash()
    {
        var folder = await SeedAsync("trash-src-", GreenMailFixture.MakeMessage("Ab in den Papierkorb", "x"));
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            if ((await root.GetSubfoldersAsync(false)).All(f => !f.Name.Equals("Trash", StringComparison.OrdinalIgnoreCase)))
                await root.CreateAsync("Trash", true);
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var source = factory.Create();
        var item = (await source.EnvelopesAsync(null, filter)).Single();

        await ((IDeletableSource)source).DeleteAsync([item], permanent: false, CancellationToken.None);

        Assert.Empty(await factory.Create().EnvelopesAsync(null, filter));
        using var check = await _fx.ConnectAsync();
        var trash = await check.GetFolderAsync("Trash");
        await trash.OpenAsync(FolderAccess.ReadOnly);
        var trashSubjects = new List<string>();
        for (var i = 0; i < trash.Count; i++)
            trashSubjects.Add((await trash.GetMessageAsync(i)).Subject ?? "");
        Assert.Contains("Ab in den Papierkorb", trashSubjects);
    }

    [DockerFact]
    public async Task Delete_UsesFolderOfEnvelope_WithFreshSourceInstance()
    {
        // No instance memory: a new source instance deletes by (folder, uid) from the envelope alone.
        var folder = await SeedAsync("fresh-",
            GreenMailFixture.MakeMessage("Bleibt", "1"),
            GreenMailFixture.MakeMessage("Weg", "2"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var items = await factory.Create().EnvelopesAsync(null, filter);
        var victim = items.Single(e => e.Subject == "Weg");

        await ((IDeletableSource)factory.Create()).DeleteAsync([victim], permanent: true, CancellationToken.None);

        Assert.Equal(["Bleibt"], (await factory.Create().EnvelopesAsync(null, filter)).Select(e => e.Subject).ToArray());
    }

    [DockerFact]
    public async Task Delete_WrongUidValidity_DeletesNothing()
    {
        var folder = await SeedAsync("unk-", GreenMailFixture.MakeMessage("Sicher", "s"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var real = (await factory.Create().EnvelopesAsync(null, filter)).Single();
        var stale = real with { SourceItemId = "999999:1" };   // UIDVALIDITY of another epoch

        await ((IDeletableSource)factory.Create()).DeleteAsync([stale], true, CancellationToken.None);

        Assert.Single(await factory.Create().EnvelopesAsync(null, filter));
    }

    [DockerFact]
    public async Task Delete_EnvelopeWithoutFolder_ThrowsAndDeletesNothing()
    {
        var folder = await SeedAsync("nofolder-", GreenMailFixture.MakeMessage("Sicher", "s"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var real = (await factory.Create().EnvelopesAsync(null, filter)).Single();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([real with { FolderPath = "" }], true, CancellationToken.None));

        Assert.Single(await factory.Create().EnvelopesAsync(null, filter));
    }

    // ---- FX1 / M2: delete addresses the folder by its original name and checks the message ----------

    private async Task<IReadOnlyList<string>> SubjectsInAsync(string fullName)
    {
        using var c = await _fx.ConnectAsync();
        var folder = await c.GetFolderAsync(fullName);
        await folder.OpenAsync(FolderAccess.ReadOnly);
        var subjects = new List<string>();
        for (var i = 0; i < folder.Count; i++)
            subjects.Add((await folder.GetMessageAsync(i)).Subject ?? "");
        await c.DisconnectAsync(true);
        return subjects;
    }

    [DockerFact]
    public async Task Delete_FolderNamesWithSlashUmlautAndSameDisplayPath_AreAddressedByOriginalName()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var parent = $"Projekte-{tag}";
        var literal = $"{parent}/Dach-bau";           // ONE folder whose name contains '/'
        var umlaut = $"Prüfung-{tag}";
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            var p = (await root.CreateAsync(parent, true))!;
            var nested = (await p.CreateAsync("Dach-bau", true))!;     // child folder: same display path as the literal one
            var lit = (await root.CreateAsync(literal, true))!;
            var um = (await root.CreateAsync(umlaut, true))!;
            foreach (var (f, subject) in new[] { (nested, "im Unterordner"), (lit, "im Ordner mit Schrägstrich"), (um, "in Prüfung") })
            {
                await f.OpenAsync(FolderAccess.ReadWrite);
                await f.AppendAsync(GreenMailFixture.MakeMessage(subject, "x"), MessageFlags.None);
            }
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        List<string> all;
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            all = (await root.GetSubfoldersAsync(false)).Select(f => f.FullName).ToList();
            await c.DisconnectAsync(true);
        }
        var filter = new SourceFilter { ExcludedFolders = all.Where(n => n != parent && n != literal && n != umlaut).ToList() };

        var items = await factory.Create().EnvelopesAsync(null, filter);
        Assert.Equal(3, items.Count);
        var inLiteral = items.Single(e => e.Subject == "im Ordner mit Schrägstrich");
        var inNested = items.Single(e => e.Subject == "im Unterordner");
        var inUmlaut = items.Single(e => e.Subject == "in Prüfung");
        Assert.Equal(inLiteral.FolderPath, inNested.FolderPath);           // the display path is ambiguous ...
        Assert.NotEqual(inLiteral.SourceFolderId, inNested.SourceFolderId); // ... the original name is not
        Assert.Equal(literal, inLiteral.SourceFolderId);
        Assert.Equal(umlaut, inUmlaut.SourceFolderId);

        await ((IDeletableSource)factory.Create()).DeleteAsync([inLiteral, inUmlaut], permanent: true, CancellationToken.None);

        Assert.Empty(await SubjectsInAsync(literal));
        Assert.Empty(await SubjectsInAsync(umlaut));
        Assert.Equal(["im Unterordner"], await SubjectsInAsync($"{parent}{(await SeparatorAsync())}Dach-bau"));
    }

    private async Task<char> SeparatorAsync()
    {
        using var c = await _fx.ConnectAsync();
        var sep = c.PersonalNamespaces[0].DirectorySeparator;
        await c.DisconnectAsync(true);
        return sep;
    }

    [DockerFact]
    public async Task Cursor_IsKeptPerOriginalFolderName_AndALegacyDisplayPathCursorIsAdopted()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var parent = $"Kursor-{tag}";
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            var p = (await root.CreateAsync(parent, true))!;
            var child = (await p.CreateAsync("Unter", true))!;
            await child.OpenAsync(FolderAccess.ReadWrite);
            await child.AppendAsync(GreenMailFixture.MakeMessage("Alt", "a"), MessageFlags.None);
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        List<string> all;
        using (var c = await _fx.ConnectAsync())
        {
            all = (await c.GetFolder(c.PersonalNamespaces[0]).GetSubfoldersAsync(false)).Select(f => f.FullName).ToList();
            await c.DisconnectAsync(true);
        }
        var filter = new SourceFilter { ExcludedFolders = all.Where(n => n != parent).ToList() };
        var first = factory.Create();
        var item = Assert.Single(await first.EnvelopesAsync(null, filter));
        var fullName = item.SourceFolderId!;
        Assert.NotEqual(item.FolderPath, fullName);                          // display path uses '/', the server name '.'

        // cursor as written by an older version: keyed by the display path
        var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(first.CurrentCursor.State)!;
        var legacy = new Dictionary<string, JsonElement> { [item.FolderPath] = state[fullName] };
        var second = factory.Create();
        Assert.Empty(await second.EnvelopesAsync(new SourceCursor("imap-test", JsonSerializer.Serialize(legacy)), filter));

        var after = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(second.CurrentCursor.State)!;
        Assert.True(after.ContainsKey(fullName));
        Assert.False(after.ContainsKey(item.FolderPath));
    }

    [DockerFact]
    public async Task Delete_MessageIdOfTheEnvelopeDiffersFromTheServer_DeletesNothingAndThrows()
    {
        var folder = await SeedAsync("midcheck-", GreenMailFixture.MakeMessage("Gleiche UID, andere Mail", "m"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var real = (await factory.Create().EnvelopesAsync(null, filter)).Single();
        Assert.NotNull(real.MessageIdHeader);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([real with { MessageIdHeader = "<andere@example.test>" }], true, CancellationToken.None));

        Assert.Single(await factory.Create().EnvelopesAsync(null, filter));
    }

    [DockerFact]
    public async Task Delete_WithoutMessageId_ComparesSizeAndDate()
    {
        var folder = await SeedAsync("sizecheck-",
            GreenMailFixture.MakeMessage("A", "kurz"), GreenMailFixture.MakeMessage("B", "etwas länger als die andere Mail"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var items = await factory.Create().EnvelopesAsync(null, filter);
        var a = items.Single(e => e.Subject == "A") with { MessageIdHeader = null };
        var b = items.Single(e => e.Subject == "B") with { MessageIdHeader = null };

        // wrong size
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([a with { Size = a.Size + 1 }], true, CancellationToken.None));
        // wrong date
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([a with { Date = a.Date!.Value.AddDays(1) }], true, CancellationToken.None));
        // nothing to compare with: refuse
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([a with { Size = null }], true, CancellationToken.None));
        Assert.Equal(2, (await factory.Create().EnvelopesAsync(null, filter)).Count);

        // a matching one passes
        await ((IDeletableSource)factory.Create()).DeleteAsync([b], true, CancellationToken.None);
        Assert.Equal(["A"], (await factory.Create().EnvelopesAsync(null, filter)).Select(e => e.Subject).ToArray());
    }

    [DockerFact]
    public async Task Delete_OneMismatchInTheBatch_DeletesNothingAtAll()
    {
        var folder = await SeedAsync("batchcheck-", GreenMailFixture.MakeMessage("Eins", "1"), GreenMailFixture.MakeMessage("Zwei", "2"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var items = await factory.Create().EnvelopesAsync(null, filter);
        var one = items.Single(e => e.Subject == "Eins");
        var two = items.Single(e => e.Subject == "Zwei") with { MessageIdHeader = "<fremd@example.test>" };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([one, two], true, CancellationToken.None));

        Assert.Equal(2, (await factory.Create().EnvelopesAsync(null, filter)).Count);
    }

    [DockerFact]
    public async Task Delete_EnvelopeWithoutSourceFolderId_ThrowsAndDeletesNothing()
    {
        var folder = await SeedAsync("noid-", GreenMailFixture.MakeMessage("Sicher", "s"));
        var (factory, _) = _fx.NewAccount();
        var filter = await FilterFor(folder);
        var real = (await factory.Create().EnvelopesAsync(null, filter)).Single();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ((IDeletableSource)factory.Create()).DeleteAsync([real with { SourceFolderId = null }], true, CancellationToken.None));

        Assert.Single(await factory.Create().EnvelopesAsync(null, filter));
    }

    [DockerFact]
    public async Task Enumerate_SkipsTrashFolder()
    {
        var own = await SeedAsync("trashskip-", GreenMailFixture.MakeMessage("Normal", "n"));
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            var trash = (await root.GetSubfoldersAsync(false)).FirstOrDefault(f => f.Name.Equals("Trash", StringComparison.OrdinalIgnoreCase))
                        ?? (await root.CreateAsync("Trash", true))!;
            await trash.OpenAsync(FolderAccess.ReadWrite);
            await trash.AppendAsync(GreenMailFixture.MakeMessage("Im Papierkorb", "t"), MessageFlags.None);
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        // Exclude all other test folders but NOT Trash: the source must skip it by itself.
        var all = await FilterFor(own);
        var filter = new SourceFilter { ExcludedFolders = all.ExcludedFolders.Where(f => !f.Equals("Trash", StringComparison.OrdinalIgnoreCase)).ToList() };

        var items = await factory.Create().EnvelopesAsync(null, filter);

        Assert.Equal(["Normal"], items.Select(e => e.Subject).ToArray());
    }

    [DockerFact]
    public async Task Enumerate_ReadsTheTrashFolder_WhenAskedFor_AndFlagsItsMessages()
    {
        var own = await SeedAsync("trashread-", GreenMailFixture.MakeMessage("Normal", "n"));
        var subject = "Im Papierkorb " + Guid.NewGuid().ToString("N")[..6];
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            var trash = (await root.GetSubfoldersAsync(false)).FirstOrDefault(f => f.Name.Equals("Trash", StringComparison.OrdinalIgnoreCase))
                        ?? (await root.CreateAsync("Trash", true))!;
            await trash.OpenAsync(FolderAccess.ReadWrite);
            await trash.AppendAsync(GreenMailFixture.MakeMessage(subject, "t"), MessageFlags.None);
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        var all = await FilterFor(own);
        var excluded = all.ExcludedFolders.Where(f => !f.Equals("Trash", StringComparison.OrdinalIgnoreCase)).ToList();

        var read = new List<SourceMessage>();
        await foreach (var m in factory.Create().EnumerateAsync(null, new SourceFilter { ExcludedFolders = excluded, IncludeTrash = true }, CancellationToken.None)) read.Add(m);

        Assert.Contains(read, m => m.Envelope.Subject == "Normal" && !m.FromTrash);
        var inTrash = Assert.Single(read, m => m.Envelope.Subject == subject);
        Assert.True(inTrash.FromTrash);
        Assert.Equal("Trash", inTrash.Envelope.FolderPath);
    }

    /// <summary>Whatever sits in the trash is never moved, flagged or expunged, even if a caller offers it (permanent or not).</summary>
    [DockerFact]
    public async Task Delete_NeverTouchesAMessageInTheTrash()
    {
        var subject = "Bleibt im Papierkorb " + Guid.NewGuid().ToString("N")[..6];
        using (var c = await _fx.ConnectAsync())
        {
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            var trash = (await root.GetSubfoldersAsync(false)).FirstOrDefault(f => f.Name.Equals("Trash", StringComparison.OrdinalIgnoreCase))
                        ?? (await root.CreateAsync("Trash", true))!;
            await trash.OpenAsync(FolderAccess.ReadWrite);
            await trash.AppendAsync(GreenMailFixture.MakeMessage(subject, "t"), MessageFlags.None);
            await c.DisconnectAsync(true);
        }
        var (factory, _) = _fx.NewAccount();
        var own = await SeedAsync("trashkeep-", GreenMailFixture.MakeMessage("Normal", "n"));
        var all = await FilterFor(own);
        var excluded = all.ExcludedFolders.Where(f => !f.Equals("Trash", StringComparison.OrdinalIgnoreCase)).ToList();
        var source = factory.Create();
        var envelopes = await source.EnvelopesAsync(null, new SourceFilter { ExcludedFolders = excluded, IncludeTrash = true });
        var victim = envelopes.Single(e => e.Subject == subject);
        Assert.Equal("Trash", victim.FolderPath);

        await ((IDeletableSource)source).DeleteAsync([victim], permanent: true, CancellationToken.None);
        await ((IDeletableSource)source).DeleteAsync([victim], permanent: false, CancellationToken.None);

        var after = await factory.Create().EnvelopesAsync(null, new SourceFilter { ExcludedFolders = excluded, IncludeTrash = true });
        Assert.Contains(after, e => e.Subject == subject && e.FolderPath == "Trash");
    }

    // ---- Tests without a server --------------------------------------------------------------

    [Fact]
    public void Cursor_RoundTrips_AsJson()
    {
        var state = new Dictionary<string, ImapFolderCursor> { ["INBOX"] = new(7, 42), ["A/B"] = new(1, 0) };
        var json = ImapCursorSerializer.Serialize(state);
        var parsed = ImapCursorSerializer.Parse(json);
        Assert.Equal(new ImapFolderCursor(7, 42), parsed["INBOX"]);
        Assert.Equal(new ImapFolderCursor(1, 0), parsed["A/B"]);
        Assert.Contains("\"uidValidity\":7", json);
        Assert.Contains("\"lastUid\":42", json);
        Assert.Empty(ImapCursorSerializer.Parse(null));
        Assert.Empty(ImapCursorSerializer.Parse(""));
    }

    [Theory]
    [InlineData("Spam", true)]
    [InlineData("spam", true)]
    [InlineData("Spam/Alt", true)]
    [InlineData("Spamfilter", false)]
    [InlineData("INBOX", false)]
    public void IsExcluded_MatchesFolderAndSubfolders(string path, bool expected) =>
        Assert.Equal(expected, ImapMailSource.IsExcluded(path, ["Spam"]));

    [Theory]
    [InlineData("Trash", FolderAttributes.None, true)]
    [InlineData("Papierkorb", FolderAttributes.None, true)]
    [InlineData("Gelöschte Elemente", FolderAttributes.None, true)]
    [InlineData("INBOX/Deleted Items", FolderAttributes.None, true)]
    [InlineData("Weg", FolderAttributes.Trash, true)]
    [InlineData("Archiv/Trash", FolderAttributes.None, false)]
    [InlineData("INBOX", FolderAttributes.None, false)]
    [InlineData("Papierkorb-Sicherung", FolderAttributes.None, false)]
    public void IsTrashFolder_RecognisesSpecialUseAndCommonNames(string path, FolderAttributes attributes, bool expected) =>
        Assert.Equal(expected, ImapMailSource.IsTrashFolder(path, attributes));

    [Fact]
    public async Task Enumerate_WithoutCredentials_FailsClearly()
    {
        var source = new ImapMailSource(
            new AccountSettings { Id = "x", DisplayName = "x", Kind = SourceKind.Imap, ImapHost = "127.0.0.1", CredentialTarget = "missing" },
            new MemoryCredentialStore());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.EnvelopesAsync(null));
        Assert.Contains("missing", ex.Message);
        Assert.DoesNotContain("password", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
