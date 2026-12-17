using System.Runtime.CompilerServices;
using Mailgrove.Agent.Cli;

namespace Mailgrove.Cli.Tests;

/// <summary>One Mailgrove.exe for the window and the command line: which arguments mean "command line", and that this never opens a window.</summary>
public sealed class SingleExeEntryTests
{
    private static string RepoRoot([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));

    [Theory]
    [InlineData("status")]
    [InlineData("search", "rechnung")]
    [InlineData("run", "--scheduled")]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("version")]
    [InlineData("--version")]
    [InlineData("STATUS", "--json")]
    [InlineData("--json", "status")]
    [InlineData("--lang", "en", "status")]
    [InlineData("agent", "run", "--scheduled")]
    [InlineData("account", "list")]
    [InlineData("sync", "--dry-run")]
    public void A_command_word_runs_the_command_line(params string[] args) => Assert.True(CliEntry.IsCliInvocation(args));

    [Theory]
    [InlineData]
    [InlineData("mailgrove://search?q=rechnung")]
    [InlineData("--search", "rechnung")]
    [InlineData("--search")]
    [InlineData("--demo")]
    [InlineData("--capture")]
    [InlineData("--wait-for-pid", "1234")]
    [InlineData("--json")]
    public void No_arguments_a_link_or_a_window_option_open_the_window(params string[] args) => Assert.False(CliEntry.IsCliInvocation(args));

    [Fact]
    public void Every_registered_command_is_recognised()
    {
        foreach (var command in CliRegistry.All)
            Assert.True(CliEntry.IsCliInvocation([.. command.Segments]), "not recognised: " + command.Path);
    }

    [Fact]
    public void The_word_agent_is_dropped_before_the_command_runs()
    {
        Assert.Equal(["run", "--scheduled"], CliEntry.ToCommandArguments(["agent", "run", "--scheduled"]));
        Assert.Equal(["status", "--json"], CliEntry.ToCommandArguments(["status", "--json"]));
    }

    [Fact]
    public void A_command_never_creates_a_window_because_the_command_line_runs_before_any_window_code()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Mailgrove.App", "Program.cs"));
        var cli = program.IndexOf("CliEntry.IsCliInvocation", StringComparison.Ordinal);
        Assert.True(cli > 0, "Program.Main does not call CliEntry");
        // Everything that starts WinUI, the instance key, the jump list or the window comes after the command line branch.
        foreach (var later in new[] { "InitializeComWrappers", "JumpListBuilder", "AppInstance.FindOrRegisterForKey", "Application.Start", "new App()" })
        {
            var at = program.IndexOf(later, StringComparison.Ordinal);
            Assert.True(at > cli, $"'{later}' must come after the command line branch");
        }
        // The branch returns the exit code of the command instead of falling through into the window.
        Assert.Contains("return Mailgrove.Agent.Cli.CliEntry.Run(args);", program);
    }

    [Fact]
    public void The_app_program_is_called_Mailgrove_and_the_console_copy_Mailgrove_com()
    {
        var app = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Mailgrove.App", "Mailgrove.App.csproj"));
        Assert.Contains("<AssemblyName>Mailgrove</AssemblyName>", app);
        var agent = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Mailgrove.Agent", "Mailgrove.Agent.csproj"));
        Assert.Contains("DestinationFiles=\"$(OutDir)Mailgrove.com\"", agent);
        Assert.Contains("<AssemblyName>Mailgrove.Agent</AssemblyName>", agent);   // the internal exe keeps its name
    }

    [Fact]
    public void The_release_uses_the_short_asset_names_and_keeps_the_pack_id()
    {
        var release = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", "release.yml"));
        Assert.Contains("--packId Mailgrove.App", release);
        Assert.Contains("--mainExe Mailgrove.exe", release);
        foreach (var name in new[] { "Mailgrove-Setup.exe", "Mailgrove-Setup.msi", "Mailgrove-Portable.zip" })
            Assert.Contains(name, release);
        Assert.DoesNotContain("Mailgrove-win-", release);
    }
}
