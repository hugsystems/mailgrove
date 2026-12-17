using Xunit;

namespace Mailgrove.E2E.Tests;

public class AgentCliLocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mg-findexe-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string Touch(params string[] parts)
    {
        var p = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "x");
        return p;
    }

    [Fact]
    public void The_agent_next_to_the_test_assembly_wins()
    {
        var beside = Touch("art", "bin", "Mailgrove.E2E.Tests", "debug_win-x64", "Mailgrove.Agent.exe");
        Touch("art", "bin", "Mailgrove.E2E.Tests", "debug_win-x64", "Mailgrove.Agent.dll");
        Touch("art", "bin", "Mailgrove.Agent", "debug_win-x64", "Mailgrove.Agent.exe");
        Touch("art", "bin", "Mailgrove.Agent", "debug_win-x64", "Mailgrove.Agent.dll");

        Assert.Equal(beside, AgentCli.FindExe(Path.GetDirectoryName(beside)!));
    }

    [Fact]
    public void A_lone_apphost_beside_the_tests_is_not_used()
    {
        var lone = Touch("art", "bin", "Mailgrove.E2E.Tests", "debug_win-x64", "Mailgrove.Agent.exe");
        var agent = Touch("art", "bin", "Mailgrove.Agent", "debug_win-x64", "Mailgrove.Agent.exe");
        Touch("art", "bin", "Mailgrove.Agent", "debug_win-x64", "Mailgrove.Agent.dll");

        Assert.Equal(agent, AgentCli.FindExe(Path.GetDirectoryName(lone)!));
    }

    [Fact]
    public void An_external_artifacts_layout_is_found_without_a_solution_file_above()
    {
        var agent = Touch("art", "bin", "Mailgrove.Agent", "debug_win-x64", "Mailgrove.Agent.exe");
        Touch("art", "bin", "Mailgrove.Agent", "debug_win-x64", "Mailgrove.Agent.dll");
        Touch("art", "bin", "Mailgrove.Agent", "release_win-x64", "Mailgrove.Agent.exe");
        Touch("art", "bin", "Mailgrove.Agent", "release_win-x64", "Mailgrove.Agent.dll");
        var tests = Path.Combine(_root, "art", "bin", "Mailgrove.E2E.Tests", "debug_win-x64");
        Directory.CreateDirectory(tests);

        Assert.Equal(agent, AgentCli.FindExe(tests));   // same configuration as the tests
    }
}
