using System.Xml;
using System.Xml.Linq;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>What the Windows Task Scheduler holds for the schedule of the settings.</summary>
public enum ScheduleHealthState
{
    /// <summary>The schedule is off (manual or disabled): no task is wanted, nothing was looked at.</summary>
    NotScheduled,
    /// <summary>The task exists and starts the agent that belongs to this install.</summary>
    Ok,
    /// <summary>The schedule is active but the task does not exist.</summary>
    TaskMissing,
    /// <summary>The task exists but starts another program (an old install folder).</summary>
    WrongAgentPath,
    /// <summary>The task exists but its definition could not be read.</summary>
    Unknown,
}

public sealed record ScheduleHealth(ScheduleHealthState State, string? ActualAgentPath = null, string? ExpectedAgentPath = null, bool IsDisabled = false)
{
    public bool NeedsRepair => State is ScheduleHealthState.TaskMissing or ScheduleHealthState.WrongAgentPath;
}

public enum ScheduleRepairOutcome
{
    NotNeeded,
    Repaired,
    Failed,
    /// <summary>The task starts another program that exists, and this copy may not take it over by itself.</summary>
    LeftAlone,
}

/// <param name="Error">Why the task could not be created (Failed only).</param>
/// <param name="AccessDenied">Windows refused it: the error says what to do.</param>
public sealed record ScheduleRepairResult(ScheduleRepairOutcome Outcome, ScheduleHealth Before, string? Error = null, bool AccessDenied = false);

/// <summary>
/// Looks at the task "\Mailgrove\ArchiveRun" and repairs it: when the schedule is active but the task is missing or starts another agent,
/// it is created again (no administrator needed: the task is LeastPrivilege, InteractiveToken, and all its triggers are for the own user). Used by the app (at start), the agent
/// command <c>schedule repair</c> and <c>status</c>.
/// </summary>
public sealed class ScheduleGuard(SchedulerService scheduler)
{
    public async Task<ScheduleHealth> CheckAsync(ScheduleSettings schedule, string agentExePath, CancellationToken ct)
    {
        if (!schedule.IsActive) return new ScheduleHealth(ScheduleHealthState.NotScheduled, null, agentExePath);
        var task = await scheduler.QueryAsync(ct);
        if (!task.Exists) return new ScheduleHealth(ScheduleHealthState.TaskMissing, null, agentExePath);
        var actual = task.Xml is null ? null : AgentPathOf(task.Xml);
        if (actual is null) return new ScheduleHealth(ScheduleHealthState.Unknown, null, agentExePath);
        return new ScheduleHealth(SamePath(actual, agentExePath) ? ScheduleHealthState.Ok : ScheduleHealthState.WrongAgentPath, actual, agentExePath, IsDisabled(task.Xml!));
    }

    /// <summary>Checks and, if the task is missing or starts another agent, creates it again. Never throws for a refused or failed create: the result says why.</summary>
    /// <param name="mayTakeOver">
    /// Asked with the program a task starts now when it is not <paramref name="agentExePath"/>; false leaves the task alone. Null (the user asked
    /// for the repair): always.
    /// </param>
    public async Task<ScheduleRepairResult> RepairAsync(ScheduleSettings schedule, string agentExePath, CancellationToken ct, Func<string, bool>? mayTakeOver = null)
    {
        var before = await CheckAsync(schedule, agentExePath, ct);
        // A new task would be switched on. Only when the user asks for the repair.
        if (!before.NeedsRepair || mayTakeOver is not null && before.IsDisabled) return new ScheduleRepairResult(ScheduleRepairOutcome.NotNeeded, before);
        if (before is { State: ScheduleHealthState.WrongAgentPath, ActualAgentPath: { } actual } && mayTakeOver?.Invoke(actual) == false)
            return new ScheduleRepairResult(ScheduleRepairOutcome.LeftAlone, before);
        try
        {
            await scheduler.InstallAsync(schedule, agentExePath, ct);
            return new ScheduleRepairResult(ScheduleRepairOutcome.Repaired, before);
        }
        catch (SchedulerAccessDeniedException ex)
        {
            return new ScheduleRepairResult(ScheduleRepairOutcome.Failed, before, ex.Message, AccessDenied: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return new ScheduleRepairResult(ScheduleRepairOutcome.Failed, before, ex.Message);
        }
    }

    /// <summary>The program the first Exec action of a task definition starts, or null if the definition cannot be read.</summary>
    public static string? AgentPathOf(string taskXml)
    {
        try
        {
            var start = taskXml.IndexOf('<');
            var doc = XDocument.Parse(start > 0 ? taskXml[start..] : taskXml);
            var command = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value.Trim();
            return string.IsNullOrEmpty(command) ? null : command;
        }
        catch (XmlException) { return null; }
    }

    /// <summary>The task was switched off in the Windows Task Scheduler. Mailgrove never does that, so somebody wanted it.</summary>
    public static bool IsDisabled(string taskXml)
    {
        try
        {
            var start = taskXml.IndexOf('<');
            var settings = XDocument.Parse(start > 0 ? taskXml[start..] : taskXml).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Settings");
            return settings?.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value.Trim() is "false" or "0";
        }
        catch (XmlException) { return false; }
    }

    /// <summary>The program of a task is provably not there. A path that lost a letter in the code page of schtasks ('?') proves nothing.</summary>
    public static bool IsProgramGone(string path) => path.IndexOfAny(['?', '\uFFFD']) < 0 && !File.Exists(Normalize(path));

    /// <summary>The path from schtasks went through the OEM code page: a letter it does not have is replaced there, which is no other program.</summary>
    private static bool SamePath(string actual, string expected) =>
        string.Equals(Normalize(actual), Normalize(expected), StringComparison.OrdinalIgnoreCase)
        || string.Equals(actual.Trim().Trim('"'), OemText.RoundTrip(expected), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
    {
        var p = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        try { return Path.GetFullPath(p); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return p; }
    }
}
