using Mailgrove.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine.Tests;

/// <summary>fingerprints.db and dedup.db only save work. A damaged one is put aside, the run goes on and says so, and nothing is stored twice or lost by it.</summary>
public sealed class DamagedCacheTests : IDisposable
{
    private readonly IDisposable _language = Mailgrove.Localization.Loc.Scope("en");
    public void Dispose() => _language.Dispose();

    private static void Damage(string file, string how)
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "-wal", "-shm" }) File.Delete(file + suffix);
        var bytes = File.ReadAllBytes(file);
        switch (how)
        {
            case "header": Array.Fill(bytes, (byte)0x55, 0, 100); break;
            case "pages": Array.Fill(bytes, (byte)0x55, 4096, bytes.Length - 4096); break;    // the page with the schema is intact
            case "cut": bytes = bytes[..4096]; break;
            case "no database": bytes = "something else"u8.ToArray(); break;
        }
        File.WriteAllBytes(file, bytes);
    }

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var file in new[] { "fingerprints", "dedup" }) foreach (var how in new[] { "header", "pages", "cut", "no database" }) data.Add(file, how);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_damaged_file_stops_no_run(string file, string how)
    {
        using var b = new DedupBench();
        for (var i = 0; i < 120; i++) { b.Put("a", "i" + i, new BenchMail("m" + i), 1); b.Put("b", "i" + i, new BenchMail("m" + i), 2); }
        await b.RunAsync("a");
        Damage(Path.Combine(b.Local, file + ".db"), how);
        b.Put("b", "new", new BenchMail("new"), 2);

        var r = await b.RunAsync("b");

        Assert.Equal((1, 120, false), (r.Added, r.Duplicates, r.Aborted));
        Assert.StartsWith($"{RunNotice.Prefix}A local helper file was damaged. Mailgrove keeps it as \"{file}.damaged-", Assert.Single(r.Errors));
        Assert.Single(Directory.GetFiles(b.Local, file + ".damaged-*.db"));
        await b.AssertNothingLostAsync(b.Visible());
        Assert.Empty((await b.RunAsync("b")).Errors);
    }

    /// <summary>What is hidden stands in dedup.db. Without it, a hidden duplicate that is read again would be shown again.</summary>
    [Theory]
    [InlineData("damaged")]
    [InlineData("deleted")]
    public async Task What_is_hidden_is_known_again_from_the_journal(string what)
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await b.DedupAsync();
        var before = b.Visible();
        if (what == "damaged") Damage(SecondaryDedup.PathFor(b.Local), "pages"); else { SqliteConnection.ClearAllPools(); SecondaryDedup.Delete(b.Local); }
        foreach (var account in new[] { "pst-a", "pst-b" })
        {
            b.ForgetCursor(account + ".pst-1");
            SqliteConnection.ClearAllPools();
            File.Delete(Path.Combine(b.Local, "sourcemap", account + ".pst-1.db"));
            Assert.Equal(0, (await b.RunAsync(account, import: true)).Added);
        }
        Assert.Equal(before, b.Visible());
        await b.AssertDeduplicatedAsync();
    }

    [Theory]
    [InlineData("fingerprints")]
    [InlineData("dedup")]
    public async Task A_deduplication_goes_on_and_says_so(string file)
    {
        using var b = await DedupSetups.TwoPstFilesAsync();
        await b.DedupAsync(apply: false);
        Damage(Path.Combine(b.Local, file + ".db"), "pages");
        var r = await b.DedupAsync();
        Assert.Equal((DedupOutcome.Completed, 6L), (r.Outcome, r.Report!.Hidden));
        Assert.Contains($"\"{file}.damaged-", r.Message);
        await b.AssertDeduplicatedAsync();
    }

    /// <summary>Another rule makes other fingerprints. Those of the old one are thrown away with their file.</summary>
    [Fact]
    public void Fingerprints_of_an_older_rule_are_thrown_away()
    {
        using var dir = new TempDir();
        var sha = new string('a', 64);
        using (var c = new SqliteConnection($"Data Source={PrintCache.PathFor(dir.Path)};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            // As commit 607ad7c wrote it, with the version of the rule in a column.
            cmd.CommandText = """
                CREATE TABLE prints (sha BLOB NOT NULL PRIMARY KEY, version INTEGER NOT NULL, print BLOB, parts BLOB, problem TEXT, properties BLOB) WITHOUT ROWID;
                CREATE TABLE names (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
                INSERT INTO prints VALUES (x'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 1, zeroblob(32), zeroblob(36), NULL, x'');
                """;
            cmd.ExecuteNonQuery();
        }
        using (var cache = new PrintCache(dir.Path))
        {
            Assert.False(cache.TryGet(sha, out _));
            Assert.Null(cache.DamagedCopy);
            cache.Set(sha, new ContentPrint(new string('b', 64), new string('c', ContentPrint.PartNames.Count * ContentPrint.PartLength)));
        }
        using var again = new PrintCache(dir.Path);
        Assert.True(again.TryGet(sha, out var print));
        Assert.Equal(new string('b', 64), print.Hash);
    }

    /// <summary>The rule before this one counted what the user did with an email. The tables are the same, only the number tells.</summary>
    [Fact]
    public void Fingerprints_of_the_rule_before_are_thrown_away()
    {
        using var dir = new TempDir();
        var sha = new string('a', 64);
        using (var cache = new PrintCache(dir.Path)) cache.Set(sha, new ContentPrint(new string('b', 64), new string('c', ContentPrint.PartNames.Count * ContentPrint.PartLength)));
        using (var same = new PrintCache(dir.Path)) Assert.True(same.TryGet(sha, out _));
        using (var c = new SqliteConnection($"Data Source={PrintCache.PathFor(dir.Path)};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 3";
            cmd.ExecuteNonQuery();
        }
        using var after = new PrintCache(dir.Path);
        Assert.False(after.TryGet(sha, out _));
        Assert.Null(after.DamagedCopy);
    }

    /// <summary>The file is locked by another program: no damage. The run works without it and leaves it alone.</summary>
    [Fact]
    public void A_locked_file_is_left_alone()
    {
        using var dir = new TempDir();
        File.WriteAllText(PrintCache.PathFor(dir.Path), "x");
        using var held = new FileStream(PrintCache.PathFor(dir.Path), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cache = new PrintCache(dir.Path);
        cache.Set(new string('a', 64), ContentPrint.Unreadable("damaged"));
        cache.Commit();
        Assert.True(cache.TryGet(new string('a', 64), out _));
        Assert.Null(cache.DamagedCopy);
    }
}
