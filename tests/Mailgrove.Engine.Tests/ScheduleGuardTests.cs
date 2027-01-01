using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// A Task Scheduler that lives in memory: schtasks.exe is never started. It answers like the German schtasks ("FEHLER: Zugriff verweigert")
/// when the task of another user or an elevated task is in the way.
/// </summary>
internal sealed class FakeTaskScheduler : IProcessRunner
{
    public const string Denied = "FEHLER: Zugriff verweigert";
    public string? TaskXml { get; set; }
    /// <summary>/Create /F over an existing task fails (the old task was created elevated or by another user).</summary>
    public bool DenyCreateOverExisting { get; set; }
    public bool DenyDelete { get; set; }
    /// <summary>Every /Create fails whose XML makes this true (null: none).</summary>
    public Func<string, bool>? DenyCreateWhen { get; set; }
    public string? OtherFailure { get; set; }
    public List<string> Calls { get; } = [];

    public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        Assert.Equal("schtasks.exe", fileName);
        Calls.Add(arguments[0]);
        switch (arguments[0])
        {
            case "/Query":
                return Task.FromResult(TaskXml is null
                    ? new ProcessResult(1, "FEHLER: Das System kann die angegebene Datei nicht finden.")
                    : new ProcessResult(0, TaskXml));
            case "/Create":
            {
                var xml = File.ReadAllText(arguments[Array.IndexOf(arguments.ToArray(), "/XML") + 1], Encoding.Unicode);
                if (OtherFailure is not null) return Task.FromResult(new ProcessResult(1, OtherFailure));
                // Like Windows for a user without administrator rights: a logon trigger without a user is one for every user of the PC.
                if (System.Xml.Linq.XDocument.Parse(xml).Descendants().Any(e => e.Name.LocalName == "LogonTrigger" && e.Elements().All(c => c.Name.LocalName != "UserId")))
                    return Task.FromResult(new ProcessResult(1, Denied));
                if ((DenyCreateOverExisting && TaskXml is not null) || (DenyCreateWhen?.Invoke(xml) ?? false))
                    return Task.FromResult(new ProcessResult(1, Denied));
                TaskXml = xml;
                return Task.FromResult(new ProcessResult(0, "ERFOLGREICH"));
            }
            case "/Delete":
                if (DenyDelete) return Task.FromResult(new ProcessResult(1, Denied));
                if (TaskXml is null) return Task.FromResult(new ProcessResult(1, "FEHLER: Das System kann die angegebene Datei nicht finden."));
                TaskXml = null;
                return Task.FromResult(new ProcessResult(0, "ERFOLGREICH"));
            default:
                throw new InvalidOperationException("unexpected schtasks call " + arguments[0]);
        }
    }
}

public class ScheduleGuardTests
{
    private const string Agent = @"C:\Users\Example\AppData\Local\Mailgrove.App\current\Mailgrove.Agent.exe";
    private const string OldAgent = @"C:\Users\Example\AppData\Local\Mailgrove.App\app-1.0.0\Mailgrove.Agent.exe";
    private static readonly ScheduleSettings Hourly = new();

    private static string TaskFor(string agent) => SchedulerService.BuildTaskXml(Hourly, agent);

    private static (ScheduleGuard Guard, FakeTaskScheduler Scheduler) Create(string? existingTaskXml)
    {
        var scheduler = new FakeTaskScheduler { TaskXml = existingTaskXml };
        return (new ScheduleGuard(new SchedulerService(scheduler)), scheduler);
    }

    // ---- the guard: missing or wrong task is recreated ------------------------------------------------

    [Fact]
    public async Task A_missing_task_is_recreated()
    {
        var (guard, scheduler) = Create(null);

        var result = await guard.RepairAsync(Hourly, Agent, default);

        Assert.Equal(ScheduleRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(ScheduleHealthState.TaskMissing, result.Before.State);
        Assert.Contains(Agent, scheduler.TaskXml);
        Assert.Equal(ScheduleHealthState.Ok, (await guard.CheckAsync(Hourly, Agent, default)).State);
    }

    [Fact]
    public async Task A_task_that_starts_another_agent_is_recreated()
    {
        var (guard, scheduler) = Create(TaskFor(OldAgent));

        var result = await guard.RepairAsync(Hourly, Agent, default);

        Assert.Equal(ScheduleRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(ScheduleHealthState.WrongAgentPath, result.Before.State);
        Assert.Equal(OldAgent, result.Before.ActualAgentPath);
        Assert.Contains(Agent, scheduler.TaskXml);
        Assert.DoesNotContain(OldAgent, scheduler.TaskXml);
    }

    [Fact]
    public async Task A_task_that_starts_the_right_agent_is_left_alone_even_with_another_spelling_of_the_path()
    {
        var (guard, scheduler) = Create(TaskFor(Agent.ToUpperInvariant()));

        var result = await guard.RepairAsync(Hourly, Agent, default);

        Assert.Equal(ScheduleRepairOutcome.NotNeeded, result.Outcome);
        Assert.Equal(ScheduleHealthState.Ok, result.Before.State);
        Assert.DoesNotContain("/Create", scheduler.Calls);
        Assert.DoesNotContain("/Delete", scheduler.Calls);
    }

    [Fact]
    public async Task A_schedule_that_is_off_is_not_looked_at_and_never_gets_a_task()
    {
        var (guard, scheduler) = Create(null);

        var result = await guard.RepairAsync(new ScheduleSettings { Mode = ScheduleMode.Manual }, Agent, default);

        Assert.Equal(ScheduleHealthState.NotScheduled, result.Before.State);
        Assert.Equal(ScheduleRepairOutcome.NotNeeded, result.Outcome);
        Assert.Empty(scheduler.Calls);
    }

    [Fact]
    public async Task A_task_definition_that_cannot_be_read_is_reported_but_not_touched()
    {
        var (guard, scheduler) = Create("this is not xml");

        var result = await guard.RepairAsync(Hourly, Agent, default);

        Assert.Equal(ScheduleHealthState.Unknown, result.Before.State);
        Assert.Equal(ScheduleRepairOutcome.NotNeeded, result.Outcome);
        Assert.DoesNotContain("/Create", scheduler.Calls);
    }

    [Fact]
    public async Task When_the_task_cannot_be_created_the_repair_says_why_and_flags_access_denied()
    {
        var (guard, scheduler) = Create(null);
        scheduler.DenyCreateWhen = _ => true;

        var result = await guard.RepairAsync(Hourly, Agent, default);

        Assert.Equal(ScheduleRepairOutcome.Failed, result.Outcome);
        Assert.True(result.AccessDenied);
        Assert.Contains("Zugriff verweigert", result.Error);
        Assert.Null(scheduler.TaskXml);
    }

    [Fact]
    public async Task A_failure_that_is_not_access_denied_is_not_flagged_as_such()
    {
        var (guard, scheduler) = Create(null);
        scheduler.OtherFailure = "FEHLER: Die Aufgaben-XML enthält einen Wert, der falsch formatiert ist.";

        var result = await guard.RepairAsync(Hourly, Agent, default);

        Assert.Equal(ScheduleRepairOutcome.Failed, result.Outcome);
        Assert.False(result.AccessDenied);
    }

    /// <summary>Windows says only "access denied". Without a task that is in the way, nobody knows why, and the message must not send the user to look for one.</summary>
    [Theory]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("de", false)]
    [InlineData("de", true)]
    public async Task Access_denied_names_an_old_task_only_when_there_is_one(string language, bool oldTask)
    {
        using var _ = Mailgrove.Localization.Loc.Scope(language);
        var scheduler = new FakeTaskScheduler { TaskXml = oldTask ? TaskFor(OldAgent) : null, DenyCreateWhen = _ => true, DenyDelete = true };
        var ex = await Assert.ThrowsAsync<SchedulerAccessDeniedException>(() => new SchedulerService(scheduler).InstallAsync(Hourly, Agent, default));
        Assert.Contains("Zugriff verweigert", ex.Message);
        Assert.Contains("mailgrove schedule repair", ex.Message);
        foreach (var claim in language == "en" ? new[] { "already exists", "Remove it" } : ["gibt es schon", "Entferne"]) Assert.Equal(oldTask, ex.Message.Contains(claim));
        Assert.DoesNotContain(language == "en" ? "another user" : "anderen Benutzer", ex.Message);
    }

    /// <summary>Somebody has switched the task off in Windows. The check at the start does not take that back; "schedule repair" was asked for.</summary>
    [Fact]
    public async Task A_task_that_is_disabled_in_windows_is_not_enabled_by_itself()
    {
        var off = TaskFor(OldAgent).Replace("<Enabled>true</Enabled>\r\n    <Hidden>", "<Enabled>false</Enabled>\r\n    <Hidden>");
        Assert.True(ScheduleGuard.IsDisabled(off));
        Assert.False(ScheduleGuard.IsDisabled(TaskFor(OldAgent)));
        var (guard, scheduler) = Create(off);
        Assert.Equal(ScheduleRepairOutcome.NotNeeded, (await guard.RepairAsync(Hourly, Agent, default, mayTakeOver: _ => true)).Outcome);
        Assert.Equal(off, scheduler.TaskXml);
        Assert.Equal(ScheduleRepairOutcome.Repaired, (await guard.RepairAsync(Hourly, Agent, default)).Outcome);
    }

    // ---- SchedulerService.InstallAsync: access denied ----------------------------------------------------

    [Fact]
    public async Task Access_denied_over_an_existing_task_deletes_it_and_creates_it_again()
    {
        var scheduler = new FakeTaskScheduler { TaskXml = TaskFor(OldAgent), DenyCreateOverExisting = true };

        await new SchedulerService(scheduler).InstallAsync(Hourly, Agent, default);

        Assert.Equal(["/Create", "/Query", "/Delete", "/Create"], scheduler.Calls);
        Assert.Contains(Agent, scheduler.TaskXml);
    }

    [Fact]
    public async Task A_plain_install_creates_once_and_never_deletes()
    {
        var scheduler = new FakeTaskScheduler { TaskXml = TaskFor(OldAgent) };

        await new SchedulerService(scheduler).InstallAsync(Hourly, Agent, default);

        Assert.Equal(["/Create"], scheduler.Calls);
        Assert.Contains(Agent, scheduler.TaskXml);
    }

    [Fact]
    public async Task When_the_old_task_cannot_be_deleted_either_a_typed_exception_with_a_hint_is_thrown_and_the_old_task_stays()
    {
        var old = TaskFor(OldAgent);
        var scheduler = new FakeTaskScheduler { TaskXml = old, DenyCreateOverExisting = true, DenyDelete = true };

        var ex = await Assert.ThrowsAsync<SchedulerAccessDeniedException>(() => new SchedulerService(scheduler).InstallAsync(Hourly, Agent, default));

        Assert.Contains("Zugriff verweigert", ex.Message);
        Assert.Equal(old, scheduler.TaskXml);
    }

    [Fact]
    public async Task When_creating_fails_again_after_the_delete_the_old_task_is_put_back()
    {
        var old = TaskFor(OldAgent);
        var scheduler = new FakeTaskScheduler { TaskXml = old, DenyCreateOverExisting = true, DenyCreateWhen = xml => xml.Contains(Agent) };

        await Assert.ThrowsAsync<SchedulerAccessDeniedException>(() => new SchedulerService(scheduler).InstallAsync(Hourly, Agent, default));

        Assert.NotNull(scheduler.TaskXml);                                           // an update must not leave the PC without its task
        Assert.Contains(OldAgent, scheduler.TaskXml);
    }

    [Fact]
    public async Task Another_failure_stays_a_plain_error_without_delete()
    {
        var scheduler = new FakeTaskScheduler { TaskXml = TaskFor(OldAgent), OtherFailure = "FEHLER: etwas anderes" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new SchedulerService(scheduler).InstallAsync(Hourly, Agent, default));

        Assert.IsNotType<SchedulerAccessDeniedException>(ex);
        Assert.Contains("etwas anderes", ex.Message);
        Assert.DoesNotContain("/Delete", scheduler.Calls);
    }

    // ---- SchedulerService.InstallAsync: the old task is never lost -----------------------------------------

    /// <summary>schtasks in memory whose answers a test scripts per call; <c>exists</c> says whether the old task is still there.</summary>
    private sealed class ScriptedRunner(Func<string, CancellationToken, ProcessResult> answer) : IProcessRunner
    {
        public List<string> Calls { get; } = [];
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add(arguments[0]);
            return Task.FromResult(answer(arguments[0], ct));
        }
    }

    [Theory]
    [InlineData(1, "FEHLER: Zugriff verweigert")]                       // cannot be read
    [InlineData(0, "")]                                                 // read, but empty
    [InlineData(0, "<Task><broken")]                                    // read, but not usable
    [InlineData(0, "<Task><Actions><Exec><Command>C:\\Users\\Ji?i\\Mailgrove.Agent.exe</Command></Exec></Actions></Task>")]   // a character was lost: this would not start
    public async Task Without_the_definition_of_the_old_task_it_is_not_deleted(int exit, string output)
    {
        var runner = new ScriptedRunner((cmd, _) => cmd switch { "/Query" => new(exit, output), "/Delete" => new(0, "OK"), _ => new(1, "FEHLER: Zugriff verweigert") });

        await Assert.ThrowsAsync<SchedulerAccessDeniedException>(() => new SchedulerService(runner).InstallAsync(Hourly, Agent, default));

        Assert.DoesNotContain("/Delete", runner.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancellation_after_the_delete_does_not_stop_the_create_or_the_restore(bool createWorks)
    {
        using var cts = new CancellationTokenSource();
        var old = TaskFor(OldAgent);
        var scheduler = new FakeTaskScheduler { TaskXml = old, DenyCreateOverExisting = true, DenyCreateWhen = createWorks ? null : xml => xml.Contains(Agent) };
        var runner = new CancelAfterDelete(scheduler, cts);

        var install = new SchedulerService(runner).InstallAsync(Hourly, Agent, cts.Token);
        if (createWorks) await install; else await Assert.ThrowsAsync<SchedulerAccessDeniedException>(() => install);

        Assert.Contains(createWorks ? Agent : OldAgent, scheduler.TaskXml);
    }

    private sealed class CancelAfterDelete(IProcessRunner inner, CancellationTokenSource cts) : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var result = await inner.RunAsync(fileName, arguments, ct);
            if (arguments[0] == "/Delete") cts.Cancel();
            return result;
        }
    }

    [Fact]
    public async Task When_the_create_after_the_delete_throws_the_old_task_is_put_back()
    {
        var scheduler = new FakeTaskScheduler { TaskXml = TaskFor(OldAgent), DenyCreateOverExisting = true };
        var runner = new ThrowOnSecondCreate(scheduler);

        await Assert.ThrowsAsync<IOException>(() => new SchedulerService(runner).InstallAsync(Hourly, Agent, default));

        Assert.Contains(OldAgent, scheduler.TaskXml);
    }

    private sealed class ThrowOnSecondCreate(IProcessRunner inner) : IProcessRunner
    {
        private int _creates;
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct) =>
            arguments[0] == "/Create" && ++_creates == 2 ? throw new IOException("disk full") : inner.RunAsync(fileName, arguments, ct);
    }

    // ---- the output of schtasks: OEM code page, not the one of this console -----------------------------------

    /// <summary>A real process writes the bytes schtasks writes (cmd "type" copies them as they are); the real Task Scheduler is not asked.</summary>
    [Fact]
    public async Task The_output_of_a_program_is_read_in_the_OEM_code_page_so_an_umlaut_in_the_path_survives()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string agent = @"C:\Users\Jörg\AppData\Local\Mailgrove.App\current\Mailgrove.Agent.exe";
        using var dir = new TempDir();
        var file = dir.Combine("task.xml");
        await File.WriteAllBytesAsync(file, OemText.Encoding.GetBytes(TaskFor(agent)));

        // The console of this process in UTF-8 (a terminal after "chcp 65001"; an app without a console is no better): it must not matter.
        var before = Console.OutputEncoding;
        ProcessResult result;
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            result = await new SystemProcessRunner().RunAsync("cmd.exe", ["/d", "/c", "type", file], default);
        }
        finally { Console.OutputEncoding = before; }

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(agent, ScheduleGuard.AgentPathOf(result.Output));
    }

    [Fact]
    public async Task A_path_with_a_letter_the_OEM_code_page_does_not_have_is_still_the_same_path()
    {
        const string agent = @"C:\Users\Łukasz\AppData\Local\Mailgrove.App\current\Mailgrove.Agent.exe";
        var runner = new ScriptedRunner((_, _) => new(0, OemText.RoundTrip(TaskFor(agent))));

        var health = await new ScheduleGuard(new SchedulerService(runner)).CheckAsync(Hourly, agent, default);

        Assert.Equal(ScheduleHealthState.Ok, health.State);
    }
}
