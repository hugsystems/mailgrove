using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>RV2-D D-02 / B-08: a damaged index.db is moved aside and recreated empty; the archive runner then rebuilds it.</summary>
public class IndexCorruptionTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task NotADatabase_IsMovedAside_RecreatedEmpty_AndFlagged()
    {
        using var dir = new TempDir();
        var path = dir.File("index.db");
        File.WriteAllText(path, "this is not an sqlite database, it is longer than a header " + new string('x', 5000));

        using var ix = new SqliteSearchIndex(path);

        Assert.True(ix.RecoveredFromCorruption);
        Assert.NotNull(ix.CorruptCopyPath);
        Assert.StartsWith(path + ".corrupt-", ix.CorruptCopyPath);
        Assert.True(File.Exists(ix.CorruptCopyPath));
        Assert.Contains("this is not an sqlite database", File.ReadAllText(ix.CorruptCopyPath!));   // kept for inspection, not deleted
        Assert.False(await ix.ContainsAsync("0".PadLeft(64, '0'), Ct));

        // the new file is a normal index
        var doc = TestMail.Doc("body after recovery", subject: "Nach der Reparatur");
        await ix.AddAsync([doc], Ct);
        Assert.True(await ix.ContainsAsync(doc.Message.Sha256, Ct));
    }

    [Fact]
    public void AcknowledgeRecovery_ClearsTheFlag_ButKeepsThePath()
    {
        using var dir = new TempDir();
        var path = dir.File("index.db");
        File.WriteAllText(path, new string('z', 4096));
        using var ix = new SqliteSearchIndex(path);

        ix.AcknowledgeRecovery();

        Assert.False(ix.RecoveredFromCorruption);
        Assert.NotNull(ix.CorruptCopyPath);
    }

    [Fact]
    public void EmptyOrFreshOrHealthyFile_IsNotTreatedAsCorrupt()
    {
        using var dir = new TempDir();
        var path = dir.File("index.db");

        using (var fresh = new SqliteSearchIndex(path)) Assert.False(fresh.RecoveredFromCorruption);
        using (var again = new SqliteSearchIndex(path)) Assert.False(again.RecoveredFromCorruption);
        Assert.Empty(Directory.GetFiles(dir.Path, "index.db.corrupt-*"));
    }

    [Fact]
    public void TwoRecoveriesInTheSameSecond_DoNotOverwriteTheFirstCopy()
    {
        using var dir = new TempDir();
        var path = dir.File("index.db");
        string? first;

        File.WriteAllText(path, "first damaged file " + new string('a', 4096));
        using (var a = new SqliteSearchIndex(path)) first = a.CorruptCopyPath;
        File.Delete(path);
        File.WriteAllText(path, "second damaged file " + new string('b', 4096));
        using var b = new SqliteSearchIndex(path);

        Assert.NotEqual(first, b.CorruptCopyPath);
        Assert.Contains("first damaged file", File.ReadAllText(first!));
        Assert.Contains("second damaged file", File.ReadAllText(b.CorruptCopyPath!));
    }
}
