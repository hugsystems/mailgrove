using Mailgrove.Localization;
using System.Diagnostics;
using System.Text;

namespace Mailgrove.Composition;

/// <summary>Finds and starts Mailgrove.Agent.exe (next to the app). The app never writes the index or the archive itself.</summary>
public static class AgentProcess
{
    public const string ExeName = "Mailgrove.Agent.exe";
    public const string OverrideEnvironmentVariable = "MAILGROVE_AGENT";

    /// <summary>Path of the agent exe: environment override, then the folder of the running app. Null if not found.</summary>
    public static string? Locate(string? baseDirectory = null)
    {
        var overridden = Environment.GetEnvironmentVariable(OverrideEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overridden) && File.Exists(overridden)) return overridden;
        var candidate = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, ExeName);
        return File.Exists(candidate) ? candidate : null;
    }

    public static ProcessStartInfo CreateStartInfo(string agentExe, IReadOnlyList<string> arguments, bool redirectOutput)
    {
        var psi = new ProcessStartInfo(agentExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = redirectOutput,
            WorkingDirectory = Path.GetDirectoryName(agentExe)!,
        };
        if (redirectOutput)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
        }
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>
    /// Runs the agent to completion, passes every output line to <paramref name="onLine"/> and returns the exit code.
    /// Cancellation asks the agent to stop gracefully first (cancel.request) and kills it only after the grace period.
    /// </summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(string agentExe, IReadOnlyList<string> arguments,
        string localDataDir, Action<string>? onLine, CancellationToken ct, TimeSpan? killAfter = null)
    {
        using var process = Process.Start(CreateStartInfo(agentExe, arguments, redirectOutput: true))
            ?? throw new InvalidOperationException("The agent could not be started.");
        var output = new StringBuilder();
        void Collect(string? line)
        {
            if (line is null) return;
            lock (output) output.AppendLine(line);
            onLine?.Invoke(line);
        }
        process.OutputDataReceived += (_, e) => Collect(e.Data);
        process.ErrorDataReceived += (_, e) => Collect(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try { Engine.CancelRequest.Request(localDataDir); } catch (IOException) { }
            _ = Task.Run(async () =>
            {
                await Task.Delay(killAfter ?? TimeSpan.FromSeconds(30));
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            });
        });
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        process.WaitForExit(); // flush the async output handlers
        lock (output) return (process.ExitCode, output.ToString());
    }
}
