using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using System.Diagnostics;
using System.Text;
using Mailgrove.Links;

namespace Mailgrove.App.Services.Integration;

public sealed record AddinRunResult(bool Started, int ExitCode, string Output);

/// <summary>Runs Mailgrove.OutlookAddin.Register.exe. A seam, so tests never touch the real registry.</summary>
public interface IAddinRunner
{
    /// <summary>False if the Register tool is not next to the app.</summary>
    bool IsAvailable { get; }
    Task<AddinRunResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct);
}

/// <summary>The real runner: starts the Register exe without a window and collects its output and exit code.</summary>
public sealed class ProcessAddinRunner : IAddinRunner
{
    public const string RelativePath = @"outlook-addin\Mailgrove.OutlookAddin.Register.exe";

    private readonly string _exe;
    private readonly TimeSpan _timeout;

    public ProcessAddinRunner(string? exePath = null, TimeSpan? timeout = null)
    {
        _exe = exePath ?? Path.Combine(AppContext.BaseDirectory, RelativePath);
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public bool IsAvailable => File.Exists(_exe);

    public async Task<AddinRunResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        if (!IsAvailable) return new AddinRunResult(false, -1, "");
        // The .NET Framework tool writes with the OEM code page of the console when its output is redirected.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        var psi = new ProcessStartInfo(_exe)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = oem,
            StandardErrorEncoding = oem,
            WorkingDirectory = Path.GetDirectoryName(_exe)!,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return new AddinRunResult(false, -1, "");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch { /* already gone */ }
                if (ct.IsCancellationRequested) throw;
                return new AddinRunResult(true, -1, "Timeout: the registration tool did not answer in time.");
            }
            return new AddinRunResult(true, process.ExitCode, (await stdout + await stderr).Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new AddinRunResult(false, -1, ex.Message);
        }
    }
}

public enum AddinState
{
    /// <summary>Not read yet.</summary>
    Unknown,
    Installed,
    NotInstalled,
    /// <summary>Some of the registration is missing (e.g. the DLL was moved).</summary>
    Incomplete,
    /// <summary>Not installed and classic Outlook is not on this PC: installing would do nothing.</summary>
    OutlookClassicNotFound,
    /// <summary>The Register tool is missing or its answer could not be read.</summary>
    Error,
}

public sealed record AddinStatus(AddinState State, bool OutlookClassicFound, string Text)
{
    public bool IsInstalled => State == AddinState.Installed;
    public static AddinStatus Unknown { get; } = new(AddinState.Unknown, false, L10n.Get("Addin.Reading"));
}

public sealed record AddinOperationResult(bool Ok, string Message);

/// <summary>
/// Reads the state of the Outlook add-in and installs/removes it through the Register tool next to the app
/// (<c>install --app &lt;App.exe&gt;</c>, <c>uninstall</c>, <c>status</c>); the exit code and the output decide what the user sees.
/// </summary>
public sealed class OutlookAddinService : IOutlookAddinService
{
    public static string RestartHint => L10n.Get("Addin.RestartHint");
    public static string ToolMissingText => L10n.Get("Addin.ToolMissing");

    private readonly IAddinRunner _runner;
    private readonly Func<bool> _isOutlookClassicInstalled;
    private readonly string _appExe;

    public OutlookAddinService(IAddinRunner runner, Func<bool> isOutlookClassicInstalled, string appExe)
    {
        _runner = runner; _isOutlookClassicInstalled = isOutlookClassicInstalled; _appExe = appExe;
    }

    public async Task<AddinStatus> GetStatusAsync(CancellationToken ct)
    {
        var outlook = _isOutlookClassicInstalled();
        if (!_runner.IsAvailable) return new AddinStatus(AddinState.Error, outlook, ToolMissingText);
        var run = await _runner.RunAsync(["status"], ct);
        if (!run.Started) return new AddinStatus(AddinState.Error, outlook, L10n.Get("Addin.ToolStart") + " " + run.Output);
        if (run.ExitCode != 0) return new AddinStatus(AddinState.Error, outlook, L10n.Format("Addin.StatusFailed", run.ExitCode) + " " + FirstLine(run.Output));
        return Interpret(run.Output, outlook);
    }

    /// <summary>Reads the first "Outlook add-in: …" line of the status output (the Register tool writes English).</summary>
    public static AddinStatus Interpret(string output, bool outlookFound)
    {
        var line = output.Replace("\r", "").Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("Outlook add-in:", StringComparison.OrdinalIgnoreCase));
        if (line is null) return new AddinStatus(AddinState.Error, outlookFound, L10n.Get("Addin.Unreadable") + " " + FirstLine(output));
        var state = line.Substring(line.IndexOf(':') + 1).Trim().ToLowerInvariant();
        // "not registered" and "incompletely registered" both contain "registered": test them first.
        if (state.StartsWith("not registered", StringComparison.Ordinal))
            return outlookFound
                ? new AddinStatus(AddinState.NotInstalled, true, L10n.Get("Addin.NotInstalled"))
                : new AddinStatus(AddinState.OutlookClassicNotFound, false, L10n.Get("Addin.NoClassic"));
        if (state.StartsWith("incomplete", StringComparison.Ordinal) || output.Contains("(MISSING)", StringComparison.Ordinal))
            return new AddinStatus(AddinState.Incomplete, outlookFound, L10n.Get("Addin.Incomplete"));
        if (state.StartsWith("registered", StringComparison.Ordinal))
            return new AddinStatus(AddinState.Installed, outlookFound,
                outlookFound ? L10n.Get("Addin.Installed") : L10n.Get("Addin.InstalledNoClassic"));
        return new AddinStatus(AddinState.Error, outlookFound, L10n.Get("Addin.Unreadable") + " " + line.Trim());
    }

    public async Task<AddinOperationResult> InstallAsync(CancellationToken ct)
    {
        if (!_runner.IsAvailable) return new AddinOperationResult(false, ToolMissingText);
        var run = await _runner.RunAsync(["install", "--app", _appExe], ct);
        var failure = Failure("Addin.ActionInstall", run);
        if (failure is not null) return failure;
        var after = await GetStatusAsync(ct);
        return after.IsInstalled
            ? new AddinOperationResult(true, L10n.Get("Addin.Installed2") + " " + RestartHint)
            : new AddinOperationResult(false, L10n.Format("Addin.InstallIncomplete", after.Text));
    }

    public async Task<AddinOperationResult> UninstallAsync(CancellationToken ct)
    {
        if (!_runner.IsAvailable) return new AddinOperationResult(false, ToolMissingText);
        var run = await _runner.RunAsync(["uninstall"], ct);
        var failure = Failure("Addin.ActionRemove", run);
        if (failure is not null) return failure;
        var after = await GetStatusAsync(ct);
        return after.State is AddinState.NotInstalled or AddinState.OutlookClassicNotFound
            ? new AddinOperationResult(true, L10n.Get("Addin.Removed") + " " + RestartHint)
            : new AddinOperationResult(false, L10n.Format("Addin.RemoveIncomplete", after.Text));
    }

    private static AddinOperationResult? Failure(string actionKey, AddinRunResult run)
    {
        var action = L10n.Get(actionKey);
        if (!run.Started) return new AddinOperationResult(false, L10n.Format("Addin.ActionNotStarted", action, run.Output).Trim());
        return run.ExitCode switch
        {
            0 => null,
            2 => new AddinOperationResult(false, L10n.Format("Addin.ActionBadCall", action, FirstLine(run.Output)).Trim()),
            _ => new AddinOperationResult(false, L10n.Format("Addin.ActionExit", action, run.ExitCode, FirstLine(run.Output)).Trim()),
        };
    }

    private static string FirstLine(string text) =>
        text.Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
}
