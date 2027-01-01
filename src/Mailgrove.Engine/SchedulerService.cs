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

/// <summary>
/// The code page console programs write in when their output is redirected and they have no visible console (schtasks.exe, the .NET Framework
/// Register tool). It is a setting of Windows, not of the culture or the console of this process. MEASURED: with a UTF-8 console, "schtasks /?"
/// on a German Windows still writes code page 850; read as UTF-8 every umlaut is lost.
/// </summary>
internal static class OemText
{
    public static Encoding Encoding { get; } = Create();

    /// <summary>What is left of a text after such a program wrote it (letters the code page does not have are replaced).</summary>
    public static string RoundTrip(string text) => Encoding.GetString(Encoding.GetBytes(text));

    private static Encoding Create()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return Encoding.GetEncoding(OperatingSystem.IsWindows() ? (int)GetOEMCP() : 65001); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Encoding.UTF8; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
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
            StandardOutputEncoding = OemText.Encoding,
            StandardErrorEncoding = OemText.Encoding,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{fileName} could not be started.");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return new ProcessResult(process.ExitCode, (await stdout) + (await stderr));
        }
        catch (OperationCanceledException)
        {
            // Given up on: it must not finish its work later, after the caller has gone on.
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* it has ended by itself */ }
            throw;
        }
    }
}

public sealed record SchedulerTaskInfo(bool Exists, string? Xml);

/// <summary>
/// Windows refused to create or replace the task (access denied). It does not say why. Only when a task with this name was found, the message names it as the reason.
/// The task that was there before is left as it was.
/// </summary>
public sealed class SchedulerAccessDeniedException : InvalidOperationException
{
    public SchedulerAccessDeniedException(string message, Exception? inner = null) : base(message, inner) { }
}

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
    public static string BuildTaskXml(ScheduleSettings schedule, string agentExePath) => BuildTaskXml(schedule, agentExePath, OwnSid());

    /// <summary>
    /// The user this process runs as, for the logon trigger. The SID and not DOMAIN\name: it stays when the account is renamed, every account has one (local, domain, Entra), and Windows need not look a
    /// name up, which can fail without a connection to the domain. It is also what Windows writes for the user of a task itself.
    /// </summary>
    private static string? OwnSid()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        return user.User?.Value;
    }

    /// <param name="userSid">
    /// Whose logon starts a run. A logon trigger without a user is one for every user of the PC: only an administrator may create it, and Windows then refuses the whole task. So without a known user
    /// there is no logon trigger. The time, daily and idle triggers have no user in the schema. The principal needs none either: schtasks enters the user who creates the task.
    /// </param>
    internal static string BuildTaskXml(ScheduleSettings schedule, string agentExePath, string? userSid)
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
        if (schedule.RunAtLogon && userSid is not null)
            triggers.Add(new XElement(Ns + "LogonTrigger",
                new XElement(Ns + "Enabled", "true"),
                new XElement(Ns + "UserId", userSid),   // the schema wants it here: after the common elements, before Delay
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

    /// <summary>Time limit for each schtasks call once the old task is being replaced; the caller's cancellation no longer counts there.</summary>
    private static readonly TimeSpan ReplaceStepLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Creates the task, or replaces the one that is there. If Windows says "access denied" (the old task was created elevated or by another
    /// user), the old task is read, deleted and the new one created; when that fails too, the old task is put back and a
    /// <see cref="SchedulerAccessDeniedException"/> says what to do. Nothing is deleted when the definition of the old task could not be read
    /// (it could not be put back), when <paramref name="mayDelete"/> is false, or for any other failure (<see cref="InvalidOperationException"/>).
    /// </summary>
    /// <param name="mayDelete">False in the update hook: it has little time and may be killed between delete and create. The app repairs the task at its start.</param>
    public async Task InstallAsync(ScheduleSettings schedule, string agentExePath, CancellationToken ct, bool mayDelete = true)
    {
        var xml = BuildTaskXml(schedule, agentExePath);
        var create = await CreateFromXmlAsync(xml, ct);
        if (create.ExitCode == 0) return;
        if (!mayDelete || !IsAccessDenied(create)) throw CreateFailed(create);

        var old = await QueryAsync(ct);
        if (old.Xml is not { } oldXml || !CanBePutBack(oldXml)) throw CreateFailed(create, old.Exists);
        ct.ThrowIfCancellationRequested();

        // From here on the PC may be without its task: finish or put the old one back, whatever the caller does meanwhile.
        try
        {
            var delete = await LimitedAsync(limit => _runner.RunAsync("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"], limit));
            if (delete.ExitCode != 0) throw CreateFailed(create, oldTask: true);   // the old task is untouched; the first answer is the reason
        }
        catch (TimeoutException) { /* it may be deleted or not: creating it settles both */ }

        try
        {
            create = await LimitedAsync(limit => CreateFromXmlAsync(xml, limit));
            if (create.ExitCode == 0) return;
        }
        catch (Exception)
        {
            await PutBackAsync(oldXml);
            throw;
        }
        await PutBackAsync(oldXml);
        throw CreateFailed(create);
    }

    /// <summary>The definition is complete XML and its program path lost no character on the way through the code page of schtasks ('?' is not allowed in a path).</summary>
    private static bool CanBePutBack(string xml) => ScheduleGuard.AgentPathOf(xml) is { } path && path.IndexOfAny(['?', '\uFFFD']) < 0;

    private async Task PutBackAsync(string oldXml)
    {
        try { await LimitedAsync(limit => CreateFromXmlAsync(oldXml, limit)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            /* best effort; the error of the create is the one that counts */
        }
    }

    private static async Task<ProcessResult> LimitedAsync(Func<CancellationToken, Task<ProcessResult>> step)
    {
        using var limit = new CancellationTokenSource(ReplaceStepLimit);
        try { return await step(limit.Token); }
        catch (OperationCanceledException ex) { throw new TimeoutException($"schtasks did not answer within {ReplaceStepLimit.TotalSeconds:0} s", ex); }
    }

    private async Task<ProcessResult> CreateFromXmlAsync(string xml, CancellationToken ct)
    {
        var xmlPath = Path.Combine(Path.GetTempPath(), "mailgrove-task-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            // schtasks expects UTF-16 with BOM for /XML.
            await File.WriteAllTextAsync(xmlPath, xml, Encoding.Unicode, ct);
            return await _runner.RunAsync("schtasks.exe", ["/Create", "/TN", TaskName, "/XML", xmlPath, "/F"], ct);
        }
        finally
        {
            AtomicFile.TryDelete(xmlPath);
        }
    }

    private static readonly string[] AccessDeniedTexts =
        ["access is denied", "access denied", "zugriff verweigert", "zugriff wurde verweigert", "0x80070005"];   // L10N-DATA: what schtasks says in English and German

    internal static bool IsAccessDenied(ProcessResult result) =>
        result.ExitCode != 0 && AccessDeniedTexts.Any(t => result.Output.Contains(t, StringComparison.OrdinalIgnoreCase));

    /// <param name="oldTask">A task with this name was found, and it is still there.</param>
    private static InvalidOperationException CreateFailed(ProcessResult result, bool oldTask = false) =>
        IsAccessDenied(result)
            ? new SchedulerAccessDeniedException(Loc.Format(oldTask ? "Scheduler.AccessDeniedOldTask" : "Scheduler.AccessDenied", TaskName, result.Output.Trim()))
            : new InvalidOperationException($"schtasks /Create failed (exit {result.ExitCode}): {result.Output.Trim()}");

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
