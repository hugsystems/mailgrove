using System.Text;
using System.Xml.Linq;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

public class SchedulerTests
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string Exe = @"C:\Program Files\Mailgrove\Mailgrove.Agent.exe";

    private static XDocument Build(ScheduleSettings s) => XDocument.Parse(SchedulerService.BuildTaskXml(s, Exe));

    /// <summary>
    /// Validates the XML against the real Task Scheduler schema without installing anything: the Schedule.Service COM object parses and
    /// validates a definition when XmlText is assigned (ITaskDefinition.XmlText); nothing is registered (no RegisterTask, no schtasks).
    /// Silently passes where the Task Scheduler COM object does not exist (non-Windows).
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void Xml_IsAcceptedByTaskSchedulerSchema_WithoutInstalling(bool logon, bool idle, bool catchUp)
    {
        if (!OperatingSystem.IsWindows()) return;
        var type = Type.GetTypeFromProgID("Schedule.Service");
        if (type is null) return;
        var xml = SchedulerService.BuildTaskXml(
            new ScheduleSettings { DailyAt = new TimeOnly(2, 30), RunAtLogon = logon, RunOnIdle = idle, CatchUpMissedRuns = catchUp }, Exe);
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        dynamic definition = service.NewTask(0);
        definition.XmlText = xml;                       // throws a COMException with the schema error if the XML is invalid
        Assert.Equal(Exe, (string)definition.Actions[1].Path);
    }

    [Fact]
    public void Xml_HasDailyLogonAndIdleTriggersAndCorrectAction()
    {
        var doc = Build(new ScheduleSettings { Mode = ScheduleMode.Daily, DailyAt = new TimeOnly(3, 15) });
        var triggers = doc.Root!.Element(T + "Triggers")!;

        var daily = triggers.Element(T + "CalendarTrigger")!;
        Assert.EndsWith("T03:15:00", daily.Element(T + "StartBoundary")!.Value);
        Assert.Equal("1", daily.Element(T + "ScheduleByDay")!.Element(T + "DaysInterval")!.Value);
        Assert.Equal("PT5M", triggers.Element(T + "LogonTrigger")!.Element(T + "Delay")!.Value);
        Assert.NotNull(triggers.Element(T + "IdleTrigger"));

        var exec = doc.Root.Element(T + "Actions")!.Element(T + "Exec")!;
        Assert.Equal(Exe, exec.Element(T + "Command")!.Value);
        Assert.Equal("run --scheduled", exec.Element(T + "Arguments")!.Value);
        Assert.Equal(@"\Mailgrove\ArchiveRun", doc.Root.Element(T + "RegistrationInfo")!.Element(T + "URI")!.Value);
    }

    [Fact]
    public void Xml_Settings_CatchUpNetworkAndRelaxedBatteryRules()
    {
        var settings = Build(new ScheduleSettings()).Root!.Element(T + "Settings")!;

        Assert.Equal("true", settings.Element(T + "StartWhenAvailable")!.Value);
        Assert.Equal("true", settings.Element(T + "RunOnlyIfNetworkAvailable")!.Value);
        Assert.Equal("false", settings.Element(T + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(T + "StopIfGoingOnBatteries")!.Value);
        Assert.Equal("IgnoreNew", settings.Element(T + "MultipleInstancesPolicy")!.Value);
        Assert.NotNull(settings.Element(T + "IdleSettings"));
    }

    [Fact]
    public void Xml_OptionalTriggersAndCatchUp_FollowSettings()
    {
        var doc = Build(new ScheduleSettings { Mode = ScheduleMode.Daily, RunAtLogon = false, RunOnIdle = false, CatchUpMissedRuns = false });
        var triggers = doc.Root!.Element(T + "Triggers")!;

        Assert.Null(triggers.Element(T + "LogonTrigger"));
        Assert.Null(triggers.Element(T + "IdleTrigger"));
        Assert.NotNull(triggers.Element(T + "CalendarTrigger"));
        Assert.Equal("false", doc.Root.Element(T + "Settings")!.Element(T + "StartWhenAvailable")!.Value);
    }

    /// <summary>
    /// A logon trigger without a user is one for every user of the PC, which only an administrator may create. The user is named by the SID: it stays when the account is renamed, and Windows does not have to
    /// look up a name (domain and Entra accounts without a connection).
    /// </summary>
    [Theory]
    [InlineData(ScheduleMode.Hourly)]
    [InlineData(ScheduleMode.Daily)]
    public void Xml_LogonTrigger_IsForTheOwnUserOnly(ScheduleMode mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var trigger = Build(new ScheduleSettings { Mode = mode }).Root!.Element(T + "Triggers")!.Element(T + "LogonTrigger")!;
        Assert.Equal(["Enabled", "UserId", "Delay"], trigger.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value, trigger.Element(T + "UserId")!.Value);
    }

    /// <summary>Without a known user the rest of the schedule still works: a trigger that Windows refuses would take all of it along.</summary>
    [Fact]
    public void Xml_WithoutAKnownUser_HasNoLogonTrigger()
    {
        var triggers = XDocument.Parse(SchedulerService.BuildTaskXml(new ScheduleSettings(), Exe, userSid: null)).Root!.Element(T + "Triggers")!;
        Assert.Equal(["TimeTrigger"], triggers.Elements().Select(e => e.Name.LocalName));
    }

    [Fact]
    public void Xml_EscapesSpecialCharactersInPath()
    {
        var xml = SchedulerService.BuildTaskXml(new ScheduleSettings(), @"C:\A&B\<x>\Agent.exe");

        Assert.Equal(@"C:\A&B\<x>\Agent.exe",
            XDocument.Parse(xml).Root!.Element(T + "Actions")!.Element(T + "Exec")!.Element(T + "Command")!.Value);
    }

    [Theory]
    [InlineData("2026-12-16T01:00:00Z", "2026-12-16T02:00:00Z")]
    [InlineData("2026-12-16T02:00:00Z", "2026-12-17T02:00:00Z")]
    [InlineData("2026-12-16T23:59:00Z", "2026-12-17T02:00:00Z")]
    public void NextRun_IsNextOccurrenceOfDailyTime(string now, string expected)
    {
        var clock = new TestClock(DateTimeOffset.Parse(now));

        var next = SchedulerService.ComputeNextRun(clock, new ScheduleSettings { Mode = ScheduleMode.Daily, DailyAt = new TimeOnly(2, 0) });

        Assert.Equal(DateTimeOffset.Parse(expected), next);
    }

    [Fact]
    public void NextRun_DisabledSchedule_IsNull()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        Assert.Null(SchedulerService.ComputeNextRun(clock, new ScheduleSettings { Enabled = false }));
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public List<(string File, string[] Args)> Calls { get; } = [];
        public string? XmlSeenAtCall { get; private set; }
        public string? XmlPath { get; private set; }
        public bool XmlIsUtf16 { get; private set; }
        public ProcessResult Result { get; set; } = new(0, "");

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Calls.Add((fileName, arguments.ToArray()));
            var i = arguments.ToList().IndexOf("/XML");
            if (i >= 0 && i + 1 < arguments.Count && arguments[0] == "/Create")
            {
                XmlPath = arguments[i + 1];
                var bytes = File.ReadAllBytes(XmlPath);
                XmlIsUtf16 = bytes is [0xFF, 0xFE, ..];
                XmlSeenAtCall = Encoding.Unicode.GetString(bytes).TrimStart('\uFEFF');
            }
            return Task.FromResult(Result);
        }
    }

    [Fact]
    public async Task Install_CallsSchtasksCreateWithXmlFile_AndCleansUp()
    {
        var runner = new FakeProcessRunner();
        var svc = new SchedulerService(runner);

        await svc.InstallAsync(new ScheduleSettings(), Exe, default);

        var call = Assert.Single(runner.Calls);
        Assert.Equal("schtasks.exe", call.File);
        Assert.Equal("/Create", call.Args[0]);
        Assert.Equal([@"\Mailgrove\ArchiveRun"], call.Args.SkipWhile(a => a != "/TN").Skip(1).Take(1).ToArray());
        Assert.Contains("/F", call.Args);
        Assert.True(runner.XmlIsUtf16);
        Assert.Contains("run --scheduled", runner.XmlSeenAtCall);
        Assert.False(File.Exists(runner.XmlPath!));
    }

    [Fact]
    public async Task Install_NonZeroExit_Throws()
    {
        var runner = new FakeProcessRunner { Result = new ProcessResult(1, "Zugriff verweigert") };

        // Since 1.2.6 "access denied" is a typed exception (the old test expected a plain InvalidOperationException); every other failure stays one.
        var ex = await Assert.ThrowsAsync<SchedulerAccessDeniedException>(() =>
            new SchedulerService(runner).InstallAsync(new ScheduleSettings(), Exe, default));

        Assert.Contains("Zugriff verweigert", ex.Message);

        var other = new FakeProcessRunner { Result = new ProcessResult(1, "FEHLER: ungültig") };
        var plain = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SchedulerService(other).InstallAsync(new ScheduleSettings(), Exe, default));
        Assert.Contains("ungültig", plain.Message);
    }

    [Fact]
    public async Task Uninstall_CallsDelete_AndReturnsFalseWhenTaskMissing()
    {
        var runner = new FakeProcessRunner();
        var svc = new SchedulerService(runner);

        Assert.True(await svc.UninstallAsync(default));
        Assert.Equal(["/Delete", "/TN", @"\Mailgrove\ArchiveRun", "/F"], runner.Calls[0].Args);

        runner.Result = new ProcessResult(1, "not found");
        Assert.False(await svc.UninstallAsync(default));
    }

    [Fact]
    public async Task Query_ReportsExistenceAndXml()
    {
        var runner = new FakeProcessRunner { Result = new ProcessResult(0, "<Task/>") };
        var svc = new SchedulerService(runner);

        var info = await svc.QueryAsync(default);

        Assert.True(info.Exists);
        Assert.Equal("<Task/>", info.Xml);
        Assert.Equal(["/Query", "/TN", @"\Mailgrove\ArchiveRun", "/XML"], runner.Calls[0].Args);

        runner.Result = new ProcessResult(1, "");
        Assert.False((await svc.QueryAsync(default)).Exists);
    }
}
