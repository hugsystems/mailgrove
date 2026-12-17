using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using Mailgrove.Contracts;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Starts one local GreenMail container for all IMAP tests (random loopback ports, unique container name)
/// and stops it afterwards. Does nothing when Docker is unavailable (tests are skipped then).
/// </summary>
public sealed class GreenMailFixture : IAsyncLifetime
{
    public const string User = "test";
    public const string Password = "secret";   // local throwaway test server only

    private string? _container;

    public int ImapPort { get; private set; }
    public int SmtpPort { get; private set; }

    public async Task InitializeAsync()
    {
        if (!Docker.Available) return;

        ImapPort = Docker.FreePort();
        SmtpPort = Docker.FreePort();
        _container = "mailgrove-test-greenmail-" + Guid.NewGuid().ToString("N")[..8];
        var (code, output) = Docker.Run(
            $"run -d --rm --name {_container} -p 127.0.0.1:{ImapPort}:3143 -p 127.0.0.1:{SmtpPort}:3025 " +
            "-e GREENMAIL_OPTS=\"-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 " +
            $"-Dgreenmail.users={User}:{Password}@localhost\" greenmail/standalone");
        if (code != 0)
            throw new InvalidOperationException("Could not start GreenMail: " + output);

        // Wait until IMAP answers and login works.
        var deadline = DateTime.UtcNow.AddSeconds(60);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var c = new ImapClient();
                await c.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.None);
                await c.AuthenticateAsync(User, Password);
                await c.DisconnectAsync(true);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(500);
            }
        }
        throw new InvalidOperationException("GreenMail did not become ready: " + last?.Message);
    }

    public Task DisposeAsync()
    {
        if (_container is not null)
            Docker.Run($"stop -t 2 {_container}", 60_000);   // --rm removes it
        return Task.CompletedTask;
    }

    /// <summary>A fresh account pointing at the container; each test uses its own folder names to stay isolated.</summary>
    public (ImapMailSourceFactory Factory, MemoryCredentialStore Creds) NewAccount(IReadOnlyList<string>? excluded = null)
    {
        var creds = new MemoryCredentialStore();
        creds.Write("test-target", User, Password);
        return (new ImapMailSourceFactory(this, creds), creds);
    }

    public async Task<ImapClient> ConnectAsync()
    {
        var c = new ImapClient();
        await c.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.None);
        await c.AuthenticateAsync(User, Password);
        return c;
    }

    /// <summary>Creates the folder (top-level path with '.'-free names) and appends messages; returns the folder's UIDVALIDITY.</summary>
    public async Task<IMailFolder> CreateFolderAsync(ImapClient client, string name)
    {
        var root = client.GetFolder(client.PersonalNamespaces[0]);
        return (await root.CreateAsync(name, true))!;
    }

    public static MimeMessage MakeMessage(string subject, string body, string? messageId = null)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("Max Muster", "max@example.test"));
        m.To.Add(new MailboxAddress("Test", "test@localhost"));
        m.Subject = subject;
        m.Date = new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.Zero);
        m.MessageId = messageId ?? $"{Guid.NewGuid():N}@example.test";
        m.Body = new TextPart("plain") { Text = body };
        return m;
    }
}

public sealed class ImapMailSourceFactory
{
    private readonly GreenMailFixture _fx;
    private readonly ICredentialStore _creds;

    internal ImapMailSourceFactory(GreenMailFixture fx, ICredentialStore creds)
    {
        _fx = fx;
        _creds = creds;
    }

    public Imap.ImapMailSource Create(int batchSize = 200) =>
        new(new AccountSettings
        {
            Id = "imap-test",
            DisplayName = "GreenMail",
            Kind = SourceKind.Imap,
            ImapHost = "127.0.0.1",
            ImapPort = _fx.ImapPort,
            ImapSsl = false,
            CredentialTarget = "test-target",
        }, _creds)
        { BatchSize = batchSize };
}

[CollectionDefinition("greenmail")]
public sealed class GreenMailCollection : ICollectionFixture<GreenMailFixture>
{
}
