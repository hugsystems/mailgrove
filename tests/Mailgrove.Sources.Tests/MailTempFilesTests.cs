using Mailgrove.Sources.Launcher;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>FX1 / N2: mail content in %TEMP% is cleaned up.</summary>
public sealed class MailTempFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Make(string sub, string name, TimeSpan age)
    {
        var dir = Path.Combine(_root, sub);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "mail content");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    [Fact]
    public void DeleteOlderThan_RemovesOnlyOldFiles_InTheMailFolders()
    {
        var oldOpen = Make("open", "a.eml", TimeSpan.FromDays(2));
        var oldView = Make("view", "b.html", TimeSpan.FromHours(30));
        var oldExport = Make("outlook-export", "c.msg", TimeSpan.FromDays(9));
        var freshOpen = Make("open", "fresh.eml", TimeSpan.FromHours(2));
        var foreign = Make("other", "keep.txt", TimeSpan.FromDays(30));      // not a Mailgrove mail folder
        var rootFile = Path.Combine(_root, "root.txt");
        File.WriteAllText(rootFile, "x");
        File.SetLastWriteTimeUtc(rootFile, DateTime.UtcNow.AddDays(-30));

        var deleted = MailTempFiles.DeleteOlderThan(TimeSpan.FromDays(1), _root);

        Assert.Equal(3, deleted);
        Assert.False(File.Exists(oldOpen));
        Assert.False(File.Exists(oldView));
        Assert.False(File.Exists(oldExport));
        Assert.True(File.Exists(freshOpen));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(rootFile));
    }

    [Fact]
    public void DeleteOlderThan_SkipsLockedFiles_AndMissingFolders_WithoutThrowing()
    {
        Assert.Equal(0, MailTempFiles.DeleteOlderThan(TimeSpan.FromDays(1), Path.Combine(_root, "does-not-exist")));

        var locked = Make("open", "locked.msg", TimeSpan.FromDays(3));
        var free = Make("open", "free.msg", TimeSpan.FromDays(3));
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))   // "open in Outlook"
            Assert.Equal(1, MailTempFiles.DeleteOlderThan(TimeSpan.FromDays(1), _root));
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(free));
    }

    [Fact]
    public void DeleteTracked_RemovesOwnFiles_KeepsLockedOnes_AndTheyAreRetriedLater()
    {
        var tracker = new MailTempFiles();
        var a = Make("open", "a.eml", TimeSpan.Zero);
        var b = Make("open", "b.eml", TimeSpan.Zero);
        var untracked = Make("open", "c.eml", TimeSpan.Zero);
        tracker.Track(a);
        tracker.Track(b);

        using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(1, tracker.DeleteTracked());
        Assert.False(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.True(File.Exists(untracked));
        Assert.Equal(1, tracker.TrackedCount);

        Assert.Equal(1, tracker.DeleteTracked());           // Outlook closed it meanwhile
        Assert.False(File.Exists(b));
        Assert.Equal(0, tracker.TrackedCount);
    }

    [Fact]
    public async Task Launcher_TracksTheFileItUnpacks_SoItCanBeDeletedOnExit()
    {
        var tracker = new MailTempFiles();
        var sha = new string('a', 64);
        var launcher = new OutlookLauncher((_, _) => Task.FromResult<Stream>(new MemoryStream("From: a@b.test\r\n\r\nx"u8.ToArray())),
            new NoopPlatform(), Path.Combine(_root, "open"), tracker);

        await launcher.OpenAsync(sha, CancellationToken.None);

        var file = Path.Combine(_root, "open", sha + ".eml");
        Assert.True(File.Exists(file));
        Assert.Equal(1, tracker.TrackedCount);
        tracker.DeleteTracked();
        Assert.False(File.Exists(file));
    }

    private sealed class NoopPlatform : ILauncherPlatform
    {
        public bool IsClassicOutlookAvailable => false;
        public string? OutlookExePath => null;
        public void DisplayMsgViaCom(string path) { }
        public void Start(System.Diagnostics.ProcessStartInfo info) { }
    }
}
