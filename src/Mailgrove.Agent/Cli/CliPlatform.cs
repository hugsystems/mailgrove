using System.Diagnostics;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Links;

namespace Mailgrove.Agent.Cli;

/// <summary>
/// What a command does outside the settings file: the Windows task, the autostart entry, the Outlook add-in registration.
/// A seam, so the tests of the commands never touch the real scheduler or registry.
/// </summary>
public interface ICliPlatform
{
    /// <summary>Creates, changes or removes the scheduled task to match <paramref name="schedule"/>. Returns a note for the user, or null.</summary>
    Task<string?> ApplyScheduleAsync(ScheduleSettings schedule, CancellationToken ct);

    /// <summary>Looks at the scheduled task without changing anything (see <see cref="ScheduleGuard"/>).</summary>
    Task<ScheduleHealth> CheckScheduleAsync(ScheduleSettings schedule, CancellationToken ct);

    /// <summary>Creates the scheduled task again when the schedule is on and the task is missing or starts another agent. The result says what happened.</summary>
    Task<ScheduleRepairResult> RepairScheduleAsync(ScheduleSettings schedule, CancellationToken ct);

    /// <summary>Sets or removes the autostart entry. Returns a note (why nothing was done, or the error), or null when it was applied.</summary>
    string? ApplyAutostart(bool on);

    /// <summary>Whether the autostart entry exists now (null = cannot tell).</summary>
    bool? AutostartEnabled();

    bool AddinToolAvailable { get; }

    /// <summary>Runs Mailgrove.OutlookAddin.Register.exe with the arguments; <c>ExitCode -1</c> if it is missing.</summary>
    Task<(int ExitCode, string Output)> RunAddinToolAsync(IReadOnlyList<string> arguments, CancellationToken ct);

    string AddinDllPath { get; }
    string? AppExePath { get; }

    /// <summary>Starts the import worker in the background when the queue has work and none is alive (after a crash or a reboot). True when one was started.</summary>
    bool EnsureImportWorker(string localDataDir, string? settingsFile);
}

/// <summary>The real platform. Test runs set MAILGROVE_NO_SCHEDULER=1, so that no task is created in the real scheduler.</summary>
public sealed class WindowsCliPlatform : ICliPlatform
{
    public const string NoSchedulerVariable = "MAILGROVE_NO_SCHEDULER";
    private static string BaseDir => AppContext.BaseDirectory;
    private static string AddinFolder => Path.Combine(BaseDir, "outlook-addin");
    private static string AddinTool => Path.Combine(AddinFolder, "Mailgrove.OutlookAddin.Register.exe");

    public string AddinDllPath => Path.Combine(AddinFolder, "Mailgrove.OutlookAddin.dll");

    public bool EnsureImportWorker(string localDataDir, string? settingsFile) => Mailgrove.Composition.ImportWorkerLauncher.EnsureRunning(localDataDir, settingsFile);

    public string? AppExePath => File.Exists(Path.Combine(BaseDir, "Mailgrove.exe")) ? Path.Combine(BaseDir, "Mailgrove.exe") : null;

    public async Task<string?> ApplyScheduleAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable(NoSchedulerVariable) == "1") return null;
        var agent = Path.Combine(BaseDir, "Mailgrove.Agent.exe");
        if (!File.Exists(agent)) return Mailgrove.Localization.Loc.Get("Cli2.AgentExeMissing");
        try
        {
            await new SchedulerService().ApplyAsync(schedule, agent, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return Mailgrove.Localization.Loc.Format("Cli2.ScheduleNotApplied", ex.Message);
        }
    }

    private static string AgentExe => Path.Combine(BaseDir, "Mailgrove.Agent.exe");

    public async Task<ScheduleHealth> CheckScheduleAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        // Without the scheduler (test runs) or without the agent next to this program there is nothing that could be compared.
        if (Environment.GetEnvironmentVariable(NoSchedulerVariable) == "1" || !File.Exists(AgentExe)) return new ScheduleHealth(ScheduleHealthState.Unknown);
        return await new ScheduleGuard(new SchedulerService()).CheckAsync(schedule, AgentExe, ct).ConfigureAwait(false);
    }

    public async Task<ScheduleRepairResult> RepairScheduleAsync(ScheduleSettings schedule, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable(NoSchedulerVariable) == "1")
            return new ScheduleRepairResult(ScheduleRepairOutcome.NotNeeded, new ScheduleHealth(ScheduleHealthState.Unknown));
        if (!File.Exists(AgentExe))
            return new ScheduleRepairResult(ScheduleRepairOutcome.Failed, new ScheduleHealth(ScheduleHealthState.Unknown), Mailgrove.Localization.Loc.Get("Cli2.AgentExeMissing"));
        return await new ScheduleGuard(new SchedulerService()).RepairAsync(schedule, AgentExe, ct).ConfigureAwait(false);
    }

    public string? ApplyAutostart(bool on)
    {
        // Only for an installed app: the entry starts Mailgrove.exe next to this program. The app applies the setting itself at its next save.
        if (AppExePath is not { } app) return Mailgrove.Localization.Loc.Get("Cli2.AutostartLater");
        try
        {
            var registration = AutostartRegistration.ForCurrentUser();
            if (on) { if (!registration.IsEnabledFor(app)) registration.Enable(app); }
            else if (registration.IsEnabled) registration.Disable();
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return Mailgrove.Localization.Loc.Format("Cli2.AutostartFailed", ex.Message);
        }
    }

    public bool? AutostartEnabled()
    {
        try { return AutostartRegistration.ForCurrentUser().IsEnabled; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    public bool AddinToolAvailable => File.Exists(AddinTool);

    public async Task<(int ExitCode, string Output)> RunAddinToolAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (!AddinToolAvailable) return (-1, "");
        // The .NET Framework tool writes in the OEM code page of the console when its output is redirected.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        var psi = new ProcessStartInfo(AddinTool)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = oem, StandardErrorEncoding = oem, WorkingDirectory = AddinFolder,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi);
        if (process is null) return (-1, "");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, (await stdout).Trim() + (await stderr).Trim());
    }
}
