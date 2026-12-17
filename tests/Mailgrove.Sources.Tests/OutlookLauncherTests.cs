using System.Diagnostics;
using Mailgrove.Sources.Launcher;
using Xunit;

namespace Mailgrove.Sources.Tests;

public sealed class OutlookLauncherTests : IDisposable
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly byte[] OleHeader = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3];
    private static readonly byte[] EmlBytes = System.Text.Encoding.ASCII.GetBytes("From: a@b.test\r\nSubject: x\r\n\r\nbody");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private OutlookLauncher Create(FakePlatform platform, byte[] content) =>
        new((sha, _) => Task.FromResult<Stream>(new MemoryStream(content)), platform, _dir);

    [Fact]
    public async Task Msg_IsUnpackedAndDisplayedViaCom()
    {
        var p = new FakePlatform { Available = true, ExePath = @"C:\Office\OUTLOOK.EXE" };
        await Create(p, OleHeader).OpenAsync(Sha, CancellationToken.None);

        var expected = Path.Combine(_dir, Sha + ".msg");
        Assert.Equal(expected, p.DisplayedMsg);
        Assert.Equal(OleHeader, File.ReadAllBytes(expected));
        Assert.Empty(p.Started);
    }

    [Fact]
    public async Task Eml_IsOpenedWithOutlookExeSlashEml()
    {
        var p = new FakePlatform { Available = true, ExePath = @"C:\Office\OUTLOOK.EXE" };
        await Create(p, EmlBytes).OpenAsync(Sha, CancellationToken.None);

        var path = Path.Combine(_dir, Sha + ".eml");
        var start = Assert.Single(p.Started);
        Assert.Equal(@"C:\Office\OUTLOOK.EXE", start.FileName);
        Assert.Equal($"/eml \"{path}\"", start.Arguments);
        Assert.False(start.UseShellExecute);
        Assert.Equal(EmlBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task WithoutClassicOutlook_FallsBackToDefaultApp()
    {
        var p = new FakePlatform { Available = false };
        await Create(p, EmlBytes).OpenAsync(Sha, CancellationToken.None);

        var start = Assert.Single(p.Started);
        Assert.Equal(Path.Combine(_dir, Sha + ".eml"), start.FileName);
        Assert.True(start.UseShellExecute);
        Assert.Null(p.DisplayedMsg);
    }

    [Fact]
    public async Task WhenComFails_FallsBackToDefaultApp()
    {
        var p = new FakePlatform { Available = true, ExePath = @"C:\x\OUTLOOK.EXE", ComThrows = true };
        await Create(p, OleHeader).OpenAsync(Sha, CancellationToken.None);

        var start = Assert.Single(p.Started);
        Assert.True(start.UseShellExecute);
        Assert.EndsWith(".msg", start.FileName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../../evil")]
    [InlineData("ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]   // upper case
    [InlineData("0123456789abcdef")]
    public async Task InvalidHash_IsRejected_NothingIsWritten(string sha)
    {
        var p = new FakePlatform { Available = true };
        await Assert.ThrowsAsync<ArgumentException>(() => Create(p, EmlBytes).OpenAsync(sha, CancellationToken.None));
        Assert.False(Directory.Exists(_dir));
        Assert.Empty(p.Started);
    }

    [Fact]
    public async Task OpeningTwice_Works()
    {
        var p = new FakePlatform { Available = false };
        var launcher = Create(p, EmlBytes);
        await launcher.OpenAsync(Sha, CancellationToken.None);
        await launcher.OpenAsync(Sha, CancellationToken.None);
        Assert.Equal(2, p.Started.Count);
        Assert.Empty(Directory.GetFiles(_dir, "*.part"));
    }

    [Fact]
    public void RealPlatform_OnThisMachine_DoesNotThrow()
    {
        // No assumption on the result (depends on installed Office); the new Outlook alone must give false.
        var platform = new WindowsLauncherPlatform();
        var available = platform.IsClassicOutlookAvailable;
        Assert.Equal(available, new OutlookLauncher((_, _) => Task.FromResult<Stream>(new MemoryStream())).IsClassicOutlookAvailable);
        // "available" requires an existing OUTLOOK.EXE.
        if (available) Assert.True(File.Exists(platform.OutlookExePath));
    }

    private sealed class FakePlatform : ILauncherPlatform
    {
        public bool Available { get; init; }
        public string? ExePath { get; init; }
        public bool ComThrows { get; init; }
        public string? DisplayedMsg { get; private set; }
        public List<ProcessStartInfo> Started { get; } = new();

        public bool IsClassicOutlookAvailable => Available;
        public string? OutlookExePath => ExePath;

        public void DisplayMsgViaCom(string path)
        {
            if (ComThrows) throw new InvalidOperationException("COM failed");
            DisplayedMsg = path;
        }

        public void Start(ProcessStartInfo info) => Started.Add(info);
    }
}
