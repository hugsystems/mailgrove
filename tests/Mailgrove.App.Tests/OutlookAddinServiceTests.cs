using Mailgrove.App.Services.Fakes;
using Mailgrove.App.Services.Integration;

namespace Mailgrove.App.Tests;

public class OutlookAddinServiceTests
{
    private const string AppExe = @"C:\Apps\Mailgrove\Mailgrove.App.exe";

    private static OutlookAddinService Create(FakeAddinRunner runner, bool outlook = true) => new(runner, () => outlook, AppExe);

    [Fact]
    public async Task Status_not_installed_with_outlook_classic()
    {
        var st = await Create(new FakeAddinRunner()).GetStatusAsync(default);
        Assert.Equal(AddinState.NotInstalled, st.State);
        Assert.Equal("Not installed", st.Text);
        Assert.True(st.OutlookClassicFound);
    }

    [Fact]
    public async Task Status_without_outlook_classic_says_so()
    {
        var st = await Create(new FakeAddinRunner(), outlook: false).GetStatusAsync(default);
        Assert.Equal(AddinState.OutlookClassicNotFound, st.State);
        Assert.Equal("Outlook classic not found", st.Text);
    }

    [Fact]
    public async Task Status_installed()
    {
        var st = await Create(new FakeAddinRunner { Installed = true }).GetStatusAsync(default);
        Assert.Equal(AddinState.Installed, st.State);
        Assert.True(st.IsInstalled);
        Assert.Equal("Installed", st.Text);
    }

    [Fact]
    public async Task Status_installed_but_outlook_gone_is_still_installed_with_a_note()
    {
        var st = await Create(new FakeAddinRunner { Installed = true }, outlook: false).GetStatusAsync(default);
        Assert.Equal(AddinState.Installed, st.State);
        Assert.Contains("Outlook classic was not found", st.Text);
    }

    [Theory]
    [InlineData("Outlook add-in: incompletely registered\r\n  COM class: yes")]
    [InlineData("Outlook add-in: incomplete\ufffd registration")]   // wrong code page: still recognized
    [InlineData("Outlook add-in: registered\r\n  File: C:\\x\\a.dll (MISSING)")]
    public void Status_incomplete(string output)
    {
        Assert.Equal(AddinState.Incomplete, OutlookAddinService.Interpret(output, true).State);
    }

    [Theory]
    [InlineData("")]
    [InlineData("irgendwas")]
    [InlineData("Outlook add-in: ???")]
    public void Status_unreadable_output_is_an_error_not_a_guess(string output)
    {
        var st = OutlookAddinService.Interpret(output, true);
        Assert.Equal(AddinState.Error, st.State);
        Assert.Contains("not readable", st.Text);
    }

    [Fact]
    public async Task Status_with_exit_code_1_is_an_error()
    {
        var runner = new FakeAddinRunner { Override = _ => new AddinRunResult(true, 1, "Error: broken") };
        var st = await Create(runner).GetStatusAsync(default);
        Assert.Equal(AddinState.Error, st.State);
        Assert.Contains("exit code 1", st.Text);
        Assert.Contains("broken", st.Text);
    }

    [Fact]
    public async Task Missing_tool_is_reported_without_starting_anything()
    {
        var runner = new FakeAddinRunner { IsAvailable = false };
        var svc = Create(runner);
        Assert.Equal(AddinState.Error, (await svc.GetStatusAsync(default)).State);
        Assert.False((await svc.InstallAsync(default)).Ok);
        Assert.False((await svc.UninstallAsync(default)).Ok);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Tool_that_cannot_be_started_is_an_error()
    {
        var runner = new FakeAddinRunner { Override = _ => new AddinRunResult(false, -1, "Access denied") };
        var st = await Create(runner).GetStatusAsync(default);
        Assert.Equal(AddinState.Error, st.State);
        Assert.Contains("Access denied", st.Text);
    }

    [Fact]
    public async Task Install_calls_the_tool_with_the_app_path_and_verifies_afterwards()
    {
        var runner = new FakeAddinRunner();
        var r = await Create(runner).InstallAsync(default);
        Assert.True(r.Ok);
        Assert.Contains("Restart Outlook", r.Message);
        Assert.Equal(["install", "--app", AppExe], runner.Calls[0]);
        Assert.Equal(["status"], runner.Calls[1]);
        Assert.True(runner.Installed);
    }

    [Fact]
    public async Task Install_failure_exit_code_is_shown_with_the_first_output_line()
    {
        var runner = new FakeAddinRunner { Override = a => a[0] == "install" ? new AddinRunResult(true, 1, "Error: add-in file not found: C:\\x.dll\r\nsecond line") : null };
        var r = await Create(runner).InstallAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("exit code 1", r.Message);
        Assert.Contains("add-in file not found", r.Message);
        Assert.DoesNotContain("zweite Zeile", r.Message);
        Assert.Single(runner.Calls);   // no status read after a failure
    }

    [Fact]
    public async Task Install_wrong_usage_exit_code_2()
    {
        var runner = new FakeAddinRunner { Override = _ => new AddinRunResult(true, 2, "Verwendung:") };
        var r = await Create(runner).InstallAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("called wrongly", r.Message);
    }

    [Fact]
    public async Task Install_that_reports_success_but_registers_nothing_is_not_success()
    {
        var runner = new FakeAddinRunner { Override = a => a[0] == "install" ? new AddinRunResult(true, 0, "ok") : null };
        var r = await Create(runner).InstallAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("incomplete", r.Message);
    }

    [Fact]
    public async Task Uninstall_calls_the_tool_and_verifies()
    {
        var runner = new FakeAddinRunner { Installed = true };
        var r = await Create(runner).UninstallAsync(default);
        Assert.True(r.Ok);
        Assert.Equal(["uninstall"], runner.Calls[0]);
        Assert.False(runner.Installed);
    }

    [Fact]
    public async Task Uninstall_that_leaves_entries_behind_is_reported()
    {
        var runner = new FakeAddinRunner { Installed = true, Override = a => a[0] == "uninstall" ? new AddinRunResult(true, 0, "Outlook add-in removed.") : null };
        var r = await Create(runner).UninstallAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("still there", r.Message);
    }

    [Fact]
    public async Task Timeout_message_of_the_process_runner_is_an_error_text()
    {
        var runner = new FakeAddinRunner { Override = _ => new AddinRunResult(true, -1, "Timeout: nix") };
        var r = await Create(runner).InstallAsync(default);
        Assert.False(r.Ok);
        Assert.Contains("Timeout", r.Message);
    }
}

/// <summary>The real runner against a tiny fake tool: arguments, exit code and output are passed through (no registry involved).</summary>
public class ProcessAddinRunnerTests
{
    [Fact]
    public async Task Missing_exe_is_not_available_and_does_not_start()
    {
        var runner = new ProcessAddinRunner(@"C:\gibt\es\nicht.exe");
        Assert.False(runner.IsAvailable);
        var r = await runner.RunAsync(["status"], default);
        Assert.False(r.Started);
    }

    [Fact]
    public async Task Runs_a_real_process_and_returns_exit_code_and_output()
    {
        // cmd.exe stands in for the tool: "echo" prints, "exit /b 3" sets the exit code.
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var runner = new ProcessAddinRunner(cmd);
        var r = await runner.RunAsync(["/c", "echo Outlook add-in: not registered. & exit /b 3"], default);
        Assert.True(r.Started);
        Assert.Equal(3, r.ExitCode);
        Assert.Contains("Outlook add-in: not registered.", r.Output);
    }

    [Fact]
    public async Task A_hanging_tool_is_killed_after_the_timeout()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var runner = new ProcessAddinRunner(cmd, TimeSpan.FromMilliseconds(500));
        var r = await runner.RunAsync(["/c", "ping -n 20 127.0.0.1 > nul"], default);
        Assert.True(r.Started);
        Assert.Equal(-1, r.ExitCode);
        Assert.Contains("Timeout", r.Output);
    }
}
