using Mailgrove.Localization;
using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Mailgrove.Contracts;

namespace Mailgrove.Engine;

public sealed record ProcessResult(int ExitCode, string Output);

/// <summary>Seam for starting external processes (schtasks.exe) so tests never touch the real Task Scheduler.</summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{fileName} could not be started.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return new ProcessResult(process.ExitCode, (await stdout) + (await stderr));
    }
}

public sealed record SchedulerTaskInfo(bool Exists, string? Xml);

/// <summary>Builds the Task Scheduler definition and installs/removes/queries it through schtasks.exe.</summary>
public sealed class SchedulerService
{
    public const string TaskName = "\\Mailgrove\\ArchiveRun";
    /// <summary>Name of the same task in development builds before the English rename.</summary>
    public const string PreviousTaskName = "\\Mailgrove\\Archivlauf";   // L10N-DATA: the old German task name
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private readonly IProcessRunner _runner;

    public SchedulerService(IProcessRunner? runner = null) => _runner = runner ?? new SystemProcessRunner();

    /// <summary>
    /// Task XML (schema 1.4) running "&lt;agent&gt; run --scheduled". Hourly (default): a time trigger repeating every hour without end,
    /// plus the logon trigger (+5 min) to catch up. Daily: one calendar trigger at the chosen time, logon and idle triggers.
    /// Overlapping runs are prevented by the run lock (and MultipleInstancesPolicy IgnoreNew); runs closer than
    /// <see cref="ScheduleSettings.EffectiveMinGap"/> are skipped by the agent.
    /// </summary>
    public static string BuildTaskXml(ScheduleSettings schedule, string agentExePath)
    {
        var triggers = new XElement(Ns + "Triggers");
        if (schedule.Mode == ScheduleMode.Hourly)
        {
            triggers.Add(new XElement(Ns + "TimeTrigger",
                new XElement(Ns + "Repetition", new XElement(Ns + "Interval", "PT1H")),
                new XElement(Ns + "StartBoundary", "2000-01-01T00:00:00"),
                new XElement(Ns + "Enabled", "true")));
        }
        else
        {
            triggers.Add(new XElement(Ns + "CalendarTrigger",
                new XElement(Ns + "StartBoundary", $"2000-01-01T{schedule.DailyAt:HH:mm:ss}"),
                new XElement(Ns + "Enabled", "true"),
                new XElement(Ns + "ScheduleByDay", new XElement(Ns + "DaysInterval", 1))));
        }
        if (schedule.RunAtLogon)
            triggers.Add(new XElement(Ns + "LogonTrigger",
                new XElement(Ns + "Enabled", "true"),
                new XElement(Ns + "Delay", "PT5M")));
        if (schedule.RunOnIdle && schedule.Mode == ScheduleMode.Daily)
            triggers.Add(new XElement(Ns + "IdleTrigger", new XElement(Ns + "Enabled", "true")));

        var task = new XElement(Ns + "Task", new XAttribute("version", "1.4"),
            new XElement(Ns + "RegistrationInfo",
                new XElement(Ns + "Description", Loc.Get("Scheduler.TaskDescription")),
                new XElement(Ns + "URI", TaskName)),
            triggers,
            new XElement(Ns + "Principals",
                new XElement(Ns + "Principal", new XAttribute("id", "Author"),
                    new XElement(Ns + "LogonType", "InteractiveToken"),
                    new XElement(Ns + "RunLevel", "LeastPrivilege"))),
            new XElement(Ns + "Settings",
                new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(Ns + "StopIfGoingOnBatteries", "false"),
                new XElement(Ns + "AllowHardTerminate", "true"),
                new XElement(Ns + "StartWhenAvailable", schedule.CatchUpMissedRuns ? "true" : "false"),
                new XElement(Ns + "RunOnlyIfNetworkAvailable", "true"),
                new XElement(Ns + "IdleSettings",
                    new XElement(Ns + "Duration", "PT10M"),
                    new XElement(Ns + "WaitTimeout", "PT1H"),
                    new XElement(Ns + "StopOnIdleEnd", "false"),
                    new XElement(Ns + "RestartOnIdle", "false")),
                new XElement(Ns + "AllowStartOnDemand", "true"),
                new XElement(Ns + "Enabled", "true"),
                new XElement(Ns + "Hidden", "false"),
                new XElement(Ns + "RunOnlyIfIdle", "false"),
                new XElement(Ns + "WakeToRun", "false"),
                new XElement(Ns + "ExecutionTimeLimit", "PT12H"),
                new XElement(Ns + "Priority", 7)),
            new XElement(Ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(Ns + "Exec",
                    new XElement(Ns + "Command", agentExePath),
                    new XElement(Ns + "Arguments", "run --scheduled"))));

        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Environment.NewLine + new XDocument(task);
    }

    /// <summary>Next run after "now": the next full hour (hourly), the next local DailyAt (daily), or null for manual/disabled schedules.</summary>
    public static DateTimeOffset? ComputeNextRun(TimeProvider clock, ScheduleSettings schedule)
    {
        if (!schedule.IsActive) return null;
        var tz = clock.LocalTimeZone;
        var localNow = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), tz);
        if (schedule.Mode == ScheduleMode.Hourly)
        {
            var nextHour = localNow.Date.AddHours(localNow.Hour + 1);
            return new DateTimeOffset(nextHour, tz.GetUtcOffset(nextHour));
        }
        var candidate = localNow.Date + schedule.DailyAt.ToTimeSpan();
        if (candidate <= localNow.DateTime) candidate = candidate.AddDays(1);
        return new DateTimeOffset(candidate, tz.GetUtcOffset(candidate));
    }

    public async Task InstallAsync(ScheduleSettings schedule, string agentExePath, CancellationToken ct)
    {
        var xmlPath = Path.Combine(Path.GetTempPath(), "mailgrove-task-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            // schtasks expects UTF-16 with BOM for /XML.
            await File.WriteAllTextAsync(xmlPath, BuildTaskXml(schedule, agentExePath), Encoding.Unicode, ct);
            var result = await _runner.RunAsync("schtasks.exe", ["/Create", "/TN", TaskName, "/XML", xmlPath, "/F"], ct);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"schtasks /Create failed (exit {result.ExitCode}): {result.Output.Trim()}");
        }
        finally
        {
            AtomicFile.TryDelete(xmlPath);
        }
    }

    /// <summary>True if the task existed and was removed.</summary>
    public async Task<bool> UninstallAsync(CancellationToken ct) =>
        (await _runner.RunAsync("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"], ct)).ExitCode == 0;

    /// <summary>Removes the task of development builds that used the German name; true if it existed (the schedule then has to be installed again).</summary>
    public async Task<bool> RemovePreviousTaskAsync(CancellationToken ct) =>
        (await _runner.RunAsync("schtasks.exe", ["/Delete", "/TN", PreviousTaskName, "/F"], ct)).ExitCode == 0;

    public async Task<SchedulerTaskInfo> QueryAsync(CancellationToken ct)
    {
        var result = await _runner.RunAsync("schtasks.exe", ["/Query", "/TN", TaskName, "/XML"], ct);
        return result.ExitCode == 0 ? new SchedulerTaskInfo(true, result.Output) : new SchedulerTaskInfo(false, null);
    }

    /// <summary>Installs the task if the schedule is enabled, otherwise removes it.</summary>
    public async Task ApplyAsync(ScheduleSettings schedule, string agentExePath, CancellationToken ct)
    {
        if (schedule.IsActive) await InstallAsync(schedule, agentExePath, ct);
        else await UninstallAsync(ct);
    }
}
