using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using Mailgrove.Contracts;

namespace Mailgrove.Cli.Tests;

/// <summary>Is a Docker daemon available? Evaluated once.</summary>
internal static class Docker
{
    public static readonly bool Available = Probe();

    private static bool Probe()
    {
        try { return Run("info --format {{.ServerVersion}}", 180_000).ExitCode == 0; }
        catch { return false; }
    }

    public static (int ExitCode, string Output) Run(string args, int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (-1, "timeout"); }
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

public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!Docker.Available) Skip = "Docker is not available; this end-to-end test needs a GreenMail container (it is NOT green when skipped).";
    }
}

/// <summary>One throw-away GreenMail container of this package (own name, loopback ports, random password). Only this container is ever stopped.</summary>
internal sealed class GreenMail : IDisposable
{
    public const string User = "cli-e2e";
    private readonly string _container;

    public int ImapPort { get; }
    public string Password { get; } = "pw-" + Guid.NewGuid().ToString("N")[..12];

    private GreenMail(string container, int port) { _container = container; ImapPort = port; }

    public static async Task<GreenMail> StartAsync()
    {
        var imap = Docker.FreePort();
        var smtp = Docker.FreePort();
        var name = "mailgrove-p5-cli-greenmail-" + Guid.NewGuid().ToString("N")[..8];
        var gm = new GreenMail(name, imap);
        var (code, output) = Docker.Run($"run -d --rm --name {name} -p 127.0.0.1:{imap}:3143 -p 127.0.0.1:{smtp}:3025 " +
            $"-e GREENMAIL_OPTS=\"-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.users={User}:{gm.Password}@localhost\" greenmail/standalone");
        if (code != 0) throw new InvalidOperationException("GreenMail could not be started: " + output);

        var deadline = DateTime.UtcNow.AddSeconds(90);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try { using var c = await gm.ConnectAsync(); await c.DisconnectAsync(true); return gm; }
            catch (Exception ex) { last = ex; await Task.Delay(500); }
        }
        gm.Dispose();
        throw new InvalidOperationException("GreenMail did not become ready: " + last?.Message);
    }

    public async Task<ImapClient> ConnectAsync()
    {
        var c = new ImapClient();
        await c.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.None);
        await c.AuthenticateAsync(User, Password);
        return c;
    }

    /// <summary>Appends invented mail with an old date, so that it is old enough for "delete after 1 day".</summary>
    public async Task SeedAsync(int count)
    {
        using var c = await ConnectAsync();
        // A normal mailbox has a Trash folder; without one Mailgrove refuses to delete ("No Trash folder on the server; nothing was deleted").
        await c.GetFolder(c.PersonalNamespaces[0]).CreateAsync("Trash", true);
        await c.Inbox.OpenAsync(FolderAccess.ReadWrite);
        for (var i = 0; i < count; i++)
        {
            var date = new DateTimeOffset(2024, 2, 1 + i, 8, 30, 0, TimeSpan.Zero);
            var m = new MimeMessage { Subject = $"Angebot Dachbau {i}", Date = date, MessageId = $"cli-e2e-{i}@example.test" };
            m.From.Add(new MailboxAddress("Max Muster", "max@example.test"));
            m.To.Add(new MailboxAddress("Test", $"{User}@localhost"));
            m.Body = new TextPart("plain") { Text = $"Guten Tag, das Angebot {i} liegt bei. Mit freundlichen Grüßen" };
            await c.Inbox.AppendAsync(m, MessageFlags.None, date);
        }
        await c.Inbox.CloseAsync();
        await c.DisconnectAsync(true);
    }

    /// <summary>Messages in INBOX that are not marked deleted.</summary>
    public async Task<int> InboxCountAsync()
    {
        using var c = await ConnectAsync();
        await c.Inbox.OpenAsync(FolderAccess.ReadOnly);
        var live = (await c.Inbox.FetchAsync(0, -1, MessageSummaryItems.Flags)).Count(s => !s.Flags!.Value.HasFlag(MessageFlags.Deleted));
        await c.DisconnectAsync(true);
        return live;
    }

    public void Dispose() => Docker.Run($"stop -t 2 {_container}", 60_000);   // --rm removes it
}
