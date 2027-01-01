using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>[Theory] that is skipped unless MAILGROVE_SCHEDULER_LIVE=1. Needs no Outlook.</summary>
public sealed class SchedulerLiveTheoryAttribute : TheoryAttribute
{
    public const string EnvVar = "MAILGROVE_SCHEDULER_LIVE";
    public SchedulerLiveTheoryAttribute() { if (Environment.GetEnvironmentVariable(EnvVar) != "1") Skip = $"Live test: only with {EnvVar}=1"; }
}

/// <summary>
/// The task definition of Mailgrove in the real Task Scheduler of Windows, best run without administrator rights. Every test uses a name of its own that no other task has, the task is disabled and starts
/// nothing, and it is removed at the end. The task of Mailgrove is neither read nor changed.
/// </summary>
public sealed class TaskSchedulerLiveTests(ITestOutputHelper output)
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private readonly SystemProcessRunner _runner = new();

    private Task<ProcessResult> SchtasksAsync(params string[] args) => _runner.RunAsync("schtasks.exe", args, CancellationToken.None);

    [SchedulerLiveTheory]
    [InlineData("hourly", true)]
    [InlineData("daily", true)]                 // with the idle trigger, which has no user in the schema
    [InlineData("daily without logon", true)]
    [InlineData("logon of every user", false)]  // the old definition: Windows refuses it without administrator rights
    public async Task A_user_without_administrator_rights_can_create_the_task(string what, bool allowed)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        output.WriteLine($"elevated: {elevated}");
        var name = @"\Mailgrove-LiveTest-" + Guid.NewGuid().ToString("N");
        var daily = what.StartsWith("daily", StringComparison.Ordinal);
        var schedule = new ScheduleSettings { Mode = daily ? ScheduleMode.Daily : ScheduleMode.Hourly, RunAtLogon = what != "daily without logon", RunOnIdle = true };
        var task = XDocument.Parse(SchedulerService.BuildTaskXml(schedule, Path.Combine(Path.GetTempPath(), "mailgrove-no-such-program.exe")));
        task.Root!.Element(T + "RegistrationInfo")!.Element(T + "URI")!.Value = name;
        task.Root.Element(T + "Settings")!.Element(T + "Enabled")!.Value = "false";
        if (what == "logon of every user") task.Descendants(T + "LogonTrigger").Single().Element(T + "UserId")!.Remove();

        Assert.NotEqual(SchedulerService.TaskName, name);
        Assert.NotEqual(0, (await SchtasksAsync("/Query", "/TN", name)).ExitCode);          // nobody has it
        var file = Path.Combine(Path.GetTempPath(), "mailgrove-livetest-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            await File.WriteAllTextAsync(file, "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Environment.NewLine + task, Encoding.Unicode);
            var create = await SchtasksAsync("/Create", "/TN", name, "/XML", file);              // without /F: never over another task
            output.WriteLine($"{what}: exit {create.ExitCode}, {create.Output.Trim()}");
            Assert.Equal(allowed || elevated, create.ExitCode == 0);
            if (create.ExitCode != 0) return;

            var query = await SchtasksAsync("/Query", "/TN", name, "/XML");
            output.WriteLine(query.Output);
            var stored = XDocument.Parse(query.Output[query.Output.IndexOf('<')..]).Root!;
            Assert.Equal("false", stored.Element(T + "Settings")!.Element(T + "Enabled")!.Value);
            Assert.Equal(identity.User, SidOf(stored.Descendants(T + "Principal").Single().Element(T + "UserId")!.Value));   // entered by Windows
            if (allowed && schedule.RunAtLogon) Assert.Equal(identity.User, SidOf(stored.Descendants(T + "LogonTrigger").Single().Element(T + "UserId")!.Value));
            Assert.Equal(daily, stored.Descendants(T + "IdleTrigger").Any());
        }
        finally
        {
            File.Delete(file);
            if ((await SchtasksAsync("/Query", "/TN", name)).ExitCode == 0)
            {
                var delete = await SchtasksAsync("/Delete", "/TN", name, "/F");
                Assert.True(delete.ExitCode == 0, $"Please remove the task {name} by hand: {delete.Output}");
            }
        }
    }

    /// <summary>Windows can give the user back as a SID or as a name.</summary>
    private static SecurityIdentifier SidOf(string user) =>
        user.StartsWith("S-1-", StringComparison.Ordinal) ? new SecurityIdentifier(user) : (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));
}
