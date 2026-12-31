using System.Diagnostics;
using Xunit;

namespace Mailgrove.E2E.Tests;

/// <summary>All classes that start agents: one after the other, and not at the same time as another test run.</summary>
[CollectionDefinition("agent-e2e")]
public sealed class AgentCollection : ICollectionFixture<Mailgrove.AgentTests.AgentTestTurn>;

/// <summary>
/// The tests end only agents that they have started themselves. The PC can run others with the same name: the user's own one, or those of another test run.
/// </summary>
[Collection("agent-e2e")]
public sealed class OwnProcessesTests
{
    /// <summary>A harmless Windows program that waits, under the name of the agent.</summary>
    private static ProcessStartInfo Waiting(string folder)
    {
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, "Mailgrove.Agent.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "waitfor.exe"), exe, overwrite: true);
        return new ProcessStartInfo(exe) { ArgumentList = { "/t", "60", "MailgroveTest" + Guid.NewGuid().ToString("N")[..8] }, UseShellExecute = false, CreateNoWindow = true };
    }

    [Fact]
    public void An_agent_of_this_run_is_known_until_it_has_ended()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mailgrove-own-" + Guid.NewGuid().ToString("N")[..8]);
        using var own = AgentCli.Start(Waiting(folder));
        try { Assert.Contains(AgentCli.Running(), p => p.Id == own.Id); }
        finally
        {
            own.Kill();
            own.WaitForExit();
            Directory.Delete(folder, true);
        }
        Assert.DoesNotContain(AgentCli.Running(), p => p.Id == own.Id);
    }

    /// <summary>Two runs at the same time work in two folders, and none deletes that of the other one.</summary>
    [Fact]
    public void Every_run_has_a_share_folder_of_its_own()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailgrove-own-" + Guid.NewGuid().ToString("N")[..8]);
        var (first, _, _) = ShareChooser.Choose(Path.Combine(root, "1"));
        Directory.CreateDirectory(first);
        File.WriteAllText(Path.Combine(first, "format.json"), "{}");
        var (second, _, _) = ShareChooser.Choose(Path.Combine(root, "2"));
        try
        {
            Assert.NotEqual(first, second);
            Assert.True(File.Exists(Path.Combine(first, "format.json")));
        }
        finally { foreach (var d in new[] { first, second, root }) if (Directory.Exists(d)) Directory.Delete(d, true); }
    }

    [Fact]
    public void An_agent_that_somebody_else_has_started_is_left_alone()
    {
        var folder = Path.Combine(Path.GetTempPath(), "mailgrove-own-" + Guid.NewGuid().ToString("N")[..8]);
        using var foreign = Process.Start(Waiting(folder))!;
        try
        {
            Assert.DoesNotContain(AgentCli.Running(), p => p.Id == foreign.Id);
            Assert.False(foreign.HasExited);
        }
        finally
        {
            foreign.Kill();
            foreign.WaitForExit();
            Directory.Delete(folder, true);
        }
    }
}
