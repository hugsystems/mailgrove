using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Builds a private copy of the agent and runs it as a separate process, like the app and the Task Scheduler do.</summary>
internal static class AgentRunner
{
    private static readonly object BuildLock = new();
    private static string? _exe;

    /// <summary>Folder that contains Mailgrove.sln (found from the test assembly location).</summary>
    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mailgrove.sln"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("Mailgrove.sln nicht gefunden");
        }
    }

    /// <summary>
    /// Builds the agent into its own folder below the scratch directory. NOT the shared bin folder: a running agent of another
    /// session (the app, another agent) would keep that folder locked.
    /// </summary>
    public static string EnsureBuilt()
    {
        lock (BuildLock)
        {
            if (_exe is not null) return _exe;
            var outDir = Path.Combine(LiveGate.ScratchDir, "agent-bin");
            var csproj = Path.Combine(RepoRoot, "src", "Mailgrove.Agent", "Mailgrove.Agent.csproj");
            var (code, output, error) = Run("dotnet", ["build", csproj, "-c", "Debug", "-o", outDir, "-nologo", "-v", "q"], null, TimeSpan.FromMinutes(5));
            var exe = Path.Combine(outDir, "Mailgrove.Agent.exe");
            if (code != 0 || !File.Exists(exe))
                throw new InvalidOperationException($"Agent-Build fehlgeschlagen (Exit {code}):\n{output}\n{error}");
            return _exe = exe;
        }
    }

    public static void DeleteBuild()
    {
        try { Directory.Delete(Path.Combine(LiveGate.ScratchDir, "agent-bin"), true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public sealed record Result(int ExitCode, string Out, string Err)
    {
        public string All => Out + Err;
    }

    /// <summary>Runs the agent with its own settings file and data folder. A hanging agent is killed (never Outlook).</summary>
    public static Result Agent(string settingsPath, string dataDir, params string[] args)
    {
        var exe = EnsureBuilt();
        for (var attempt = 1; ; attempt++)
        {
            var (code, o, e) = Run(exe, [.. args, "--settings", settingsPath, "--lang", "en"],
                new Dictionary<string, string> { [AppSettings.DataDirEnvironmentVariable] = dataDir }, TimeSpan.FromMinutes(8));
            // Exit 3 = another agent run holds the machine-wide single-instance lock (e.g. another session): wait and retry.
            if (code == 3 && attempt < 6) { Thread.Sleep(TimeSpan.FromSeconds(20)); continue; }
            return new Result(code, o, e);
        }
    }

    public static (int Code, string Out, string Err) Run(string file, IEnumerable<string> args, IDictionary<string, string>? env, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException($"{Path.GetFileName(file)} lief länger als {timeout.TotalMinutes:0} min und wurde beendet.");
        }
        p.WaitForExit();
        return (p.ExitCode, stdout.Result, stderr.Result);
    }

    public static void WriteSettings(string path, AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(settings, SettingsService.JsonOptions), new UTF8Encoding(false));
    }
}
