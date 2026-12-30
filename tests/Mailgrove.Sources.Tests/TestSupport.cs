using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Mailgrove.Contracts;
using Xunit;
using SourceFilter = Mailgrove.Contracts.SourceFilter;

namespace Mailgrove.Sources.Tests;

/// <summary>In-memory credential store for tests (never touches the Windows Credential Manager).</summary>
public sealed class MemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, (string, string)> _items = new();
    public (string User, string Secret)? Read(string target) => _items.TryGetValue(target, out var v) ? v : null;
    public void Write(string target, string user, string secret) => _items[target] = (user, secret);
    public void Delete(string target) => _items.Remove(target);
}

internal static class SourceTestExtensions
{
    /// <summary>Drains a source, opening and reading each message's content before advancing (as the engine does).</summary>
    public static async Task<List<(MessageEnvelope Envelope, byte[] Content)>> ReadAllAsync(
        this IMailSource source, SourceCursor? cursor, SourceFilter? filter = null)
    {
        var result = new List<(MessageEnvelope, byte[])>();
        await foreach (var m in source.EnumerateAsync(cursor, filter ?? new SourceFilter(), CancellationToken.None))
        {
            await using var stream = await m.OpenContent(CancellationToken.None);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            result.Add((m.Envelope, ms.ToArray()));
        }
        return result;
    }

    /// <summary>Drains a source without opening content.</summary>
    public static async Task<List<MessageEnvelope>> EnvelopesAsync(
        this IMailSource source, SourceCursor? cursor, SourceFilter? filter = null)
    {
        var result = new List<MessageEnvelope>();
        await foreach (var m in source.EnumerateAsync(cursor, filter ?? new SourceFilter(), CancellationToken.None))
            result.Add(m.Envelope);
        return result;
    }
}

/// <summary>Is a working Docker daemon available? Evaluated once.</summary>
internal static class Docker
{
    public static readonly bool Available = Probe();

    private static bool Probe()
    {
        // CI on Windows runners: Docker is there but cannot run the Linux GreenMail image, so the job switches the container tests off.
        if (Environment.GetEnvironmentVariable("MAILGROVE_E2E_NO_DOCKER") == "1") return false;
        try
        {
            var (code, _) = Run("info --format {{.ServerVersion}}", 180_000);
            return code == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (int ExitCode, string Output) Run(string args, int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo("docker", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            return (-1, "timeout");
        }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>[Fact] that is reported as skipped when Docker is not available.</summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!Docker.Available)
            Skip = "Docker is not available; GreenMail-based IMAP test skipped.";
    }
}
