using Mailgrove.Agent;
using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

public class CommandLineTests
{
    [Fact]
    public void Run_ParsesOptions()
    {
        var cmd = CommandLine.Parse(["run", "--account", "lima", "--scheduled", "--dry-run-delete"]);

        Assert.Equal("run", cmd.Name);
        Assert.Equal("lima", cmd.Option("account"));
        Assert.True(cmd.Flag("scheduled"));
        Assert.True(cmd.Flag("dry-run-delete"));
        Assert.Null(cmd.Error);
    }

    [Fact]
    public void ImportPst_RequiresAPath_AccountIsOptional_AddressAndAnalyzeAreAccepted()
    {
        Assert.NotNull(CommandLine.Parse(["import-pst", "--account", "x"]).Error);

        var plain = CommandLine.Parse(["import-pst", @"D:\a.pst"]);   // U1: an import entry is created, no account needed
        Assert.Null(plain.Error);

        var ok = CommandLine.Parse(["import-pst", @"D:\a b.pst", "--account", "x"]);
        Assert.Null(ok.Error);
        Assert.Equal(@"D:\a b.pst", ok.Positional);
        Assert.Equal("x", ok.Option("account"));

        var entry = CommandLine.Parse(["import-pst", @"D:\a.pst", "--address", "me@example.test", "--analyze", "--json"]);
        Assert.Null(entry.Error);
        Assert.Equal("me@example.test", entry.Option("address"));
        Assert.True(entry.Flag("analyze"));
    }

    [Fact]
    public void Search_TakesQueryAsPositional()
    {
        var cmd = CommandLine.Parse(["search", "from:max rechnung"]);

        Assert.Null(cmd.Error);
        Assert.Equal("from:max rechnung", cmd.Positional);
        Assert.NotNull(CommandLine.Parse(["search"]).Error);
    }

    [Fact]
    public void Verify_Deep_RebuildIndex_Status()
    {
        Assert.True(CommandLine.Parse(["verify", "--deep"]).Flag("deep"));
        Assert.False(CommandLine.Parse(["verify"]).Flag("deep"));
        Assert.Null(CommandLine.Parse(["rebuild-index"]).Error);
        Assert.Null(CommandLine.Parse(["status"]).Error);
    }

    [Fact]
    public void UnknownCommandOrOption_IsAnError()
    {
        Assert.NotNull(CommandLine.Parse(["frobnicate"]).Error);
        Assert.NotNull(CommandLine.Parse(["run", "--bogus"]).Error);
        Assert.NotNull(CommandLine.Parse(["run", "--account"]).Error);
        Assert.NotNull(CommandLine.Parse([]).Error);
    }
}

public class FileLogTests
{
    [Fact]
    public void WritesDailyFile_AndDeletesOldLogs()
    {
        using var dir = new TempDir();
        var logs = dir.Combine("logs");
        Directory.CreateDirectory(logs);
        var old = Path.Combine(logs, "agent-20200101.log");
        File.WriteAllText(old, "old");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-60));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));

        var log = new FileLog(logs, clock, keepDays: 14);
        log.Info("hello");
        log.Error("bad", new InvalidOperationException("boom"));

        Assert.False(File.Exists(old));
        var text = File.ReadAllText(Path.Combine(logs, "agent-20261216.log"));
        Assert.Contains("INFO", text);
        Assert.Contains("hello", text);
        Assert.Contains("ERROR", text);
        Assert.Contains("boom", text);
    }
}
