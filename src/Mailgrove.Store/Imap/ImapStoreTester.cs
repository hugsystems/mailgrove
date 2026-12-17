using Mailgrove.Localization;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace Mailgrove.Store;

public enum ImapTestLevel { Ok, Warning, Failed }

/// <summary>One line of the connection test of an IMAP target.</summary>
public sealed record ImapTestStep(string Name, ImapTestLevel Level, string Detail);

/// <summary>
/// "Test storage location" for an IMAP target: connect and log in, namespace and separator, UIDPLUS, create a folder of its own
/// (<c>Mailgrove-Verbindungstest-&lt;random&gt;</c> at the top level), append a small mail with the real code path, read it back and compare the hash,
/// then delete the test folder with its content again. Only what the test created is ever touched; the base folder of the archive is not.
/// </summary>
public static class ImapStoreTester
{
    public const string TestFolderPrefix = "Mailgrove-Verbindungstest-";

    /// <summary>Connect and log in, nothing else (status display): reachable, or the plain-language reason why not. Never throws for server or network problems.</summary>
    public static async Task<(bool Reachable, string? Error)> ProbeAsync(ImapStoreOptions options, TimeSpan timeout, CancellationToken ct = default)
    {
        var target = new StoreTarget("probe", "probe", "imap://probe", false, options);
        // The local map is only read when the folder exists; a probe never writes.
        var mirror = new ImapMirror(target, Path.Combine(Path.GetTempPath(), "mailgrove-imap-probe-" + Guid.NewGuid().ToString("N")[..8]), null, readOnly: true);
        try
        {
            var r = await mirror.ProbeAsync(timeout, ct).ConfigureAwait(false);
            return (r.Reachable, r.Error);
        }
        catch (ImapTargetException ex)
        {
            return (false, ex.Message);
        }
    }

    public static async Task<IReadOnlyList<ImapTestStep>> RunAsync(ImapStoreOptions options, CancellationToken ct)
    {
        var steps = new List<ImapTestStep>();
        var cred = options.Credentials();
        if (cred is null)
        {
            steps.Add(new(Loc.Get("Test.Credentials"), ImapTestLevel.Failed, Loc.Get("Imap.CredentialsMissing")));
            return steps;
        }
        var user = string.IsNullOrWhiteSpace(options.User) ? cred.Value.User : options.User!;

        using var client = new ImapClient { Timeout = 30_000 };
        IMailFolder? testFolder = null;
        try
        {
            if (options.AcceptAnyCertificate) client.ServerCertificateValidationCallback = (_, _, _, _) => true;
            var security = !options.Ssl ? SecureSocketOptions.None : options.Port == 993 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await client.ConnectAsync(options.Host, options.Port, security, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                steps.Add(new(Loc.Get("Test.Reachable"), ImapTestLevel.Failed, Loc.Format("Test.Imap.NoAnswer20", options.Host, options.Port)));
                return steps;
            }
            catch (SslHandshakeException ex)
            {
                steps.Add(new(Loc.Get("Test.Reachable"), ImapTestLevel.Failed, Loc.Format("Test.Imap.Tls", options.Host, options.Port, ex.Message)));
                return steps;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or ProtocolException)
            {
                steps.Add(new(Loc.Get("Test.Reachable"), ImapTestLevel.Failed, Loc.Format("Test.Imap.Unreachable", options.Host, options.Port, ex.Message)));
                return steps;
            }
            steps.Add(new(Loc.Get("Test.Reachable"), ImapTestLevel.Ok, $"{options.Host}:{options.Port}, {(options.Ssl ? (options.Port == 993 ? "TLS" : "STARTTLS") : Loc.Get("Test.Imap.Unencrypted"))}"));
            if (!options.Ssl)
                steps.Add(new(Loc.Get("Test.Encryption"), ImapTestLevel.Warning, Loc.Get("Test.Imap.PlainWarning")));

            client.AuthenticationMechanisms.Remove("XOAUTH2");
            try { await client.AuthenticateAsync(user, cred.Value.Secret, ct).ConfigureAwait(false); }
            catch (AuthenticationException)
            {
                steps.Add(new(Loc.Get("Test.SignIn"), ImapTestLevel.Failed, Loc.Format("Test.Imap.LoginFailed", user)));
                return steps;
            }
            steps.Add(new(Loc.Get("Test.SignIn"), ImapTestLevel.Ok, user));

            var ns = client.PersonalNamespaces[0];
            steps.Add(new(Loc.Get("Test.Imap.Separator"), ImapTestLevel.Ok, Loc.Format("Test.Imap.SeparatorDetail", ns.DirectorySeparator, ns.Path.Length == 0 ? Loc.Get("Test.Imap.Root") : ns.Path)));
            steps.Add(client.Capabilities.Contains(ImapCapability.UidPlus)
                ? new("UIDPLUS", ImapTestLevel.Ok, Loc.Get("Test.Imap.UidPlusYes"))
                : new("UIDPLUS", ImapTestLevel.Warning, Loc.Get("Test.Imap.UidPlusNo")));

            // Own test folder, a probe mail through the real write path, read back, removed again.
            var root = client.GetFolder(ns);
            var name = TestFolderPrefix + Guid.NewGuid().ToString("N")[..8];
            try
            {
                testFolder = await root.CreateAsync(name, true, ct).ConfigureAwait(false);
                steps.Add(new(Loc.Get("Test.CreateFolder"), ImapTestLevel.Ok, name));
            }
            catch (ImapCommandException ex)
            {
                steps.Add(new(Loc.Get("Test.CreateFolder"), ImapTestLevel.Failed, Loc.Format("Test.Imap.NoFolderRights", ex.Message)));
                return steps;
            }

            var payload = new byte[16 * 1024];
            RandomNumberGenerator.Fill(payload);
            var body = "Subject: Mailgrove Verbindungstest\r\nFrom: test@mailgrove.invalid\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\n" +
                       "Message-ID: <" + Guid.NewGuid().ToString("N") + "@mailgrove.invalid>\r\n\r\n" + Convert.ToBase64String(payload) + "\r\n";
            var original = System.Text.Encoding.ASCII.GetBytes(body);
            var sha = ImapRaw.Sha256Hex(original);
            try
            {
                await using var appender = await RawImapAppender.ConnectAsync(options, user, cred.Value.Secret, ct).ConfigureAwait(false);
                var withHeader = ImapRaw.WithHashHeader(original, sha);
                var folder = testFolder!;
                var appended = await appender.AppendAsync(folder.FullName, seen: true, new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero), withHeader, ct).ConfigureAwait(false);
                steps.Add(new(Loc.Get("Test.Imap.WriteMail"), ImapTestLevel.Ok, Loc.Format("Test.Imap.WriteDetail", withHeader.Length / 1024)));

                await folder.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);
                var uid = appended is { } a && a.Validity == folder.UidValidity ? new UniqueId(a.Uid) : (UniqueId?)null;
                if (uid is null)
                {
                    var found = await folder.SearchAsync(MailKit.Search.SearchQuery.HeaderContains(ImapRaw.HashHeader, sha), ct).ConfigureAwait(false);
                    uid = found.Count > 0 ? found[0] : null;
                }
                if (uid is not { } id) { steps.Add(new(Loc.Get("Test.Imap.ReadBack"), ImapTestLevel.Failed, Loc.Get("Test.Imap.WrittenNotFound"))); return steps; }
                using var stream = await folder.GetStreamAsync(id, ct).ConfigureAwait(false);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
                var check = ImapMirror.CheckContent(ms.ToArray(), sha, sha, ImapRaw.Sha256Hex(ImapRaw.NormalizeLineBreaks(original)));
                steps.Add(check.Ok
                    ? new(Loc.Get("Test.Imap.ReadBackChecksum"), ImapTestLevel.Ok, check.Normalized ? Loc.Get("Test.Imap.ShaOkCrlf") : Loc.Get("Test.ShaOk"))
                    : new(Loc.Get("Test.Imap.ReadBackChecksum"), ImapTestLevel.Failed, check.Problem ?? Loc.Get("Test.Imap.MailDiffers")));
            }
            catch (Exception ex) when (ex is ImapRefusedException or ImapCommandException)
            {
                steps.Add(new(Loc.Get("Test.Imap.WriteMail"), ImapTestLevel.Failed, Loc.Format("Test.Imap.WriteRefused", ex.Message)));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            steps.Add(new(Loc.Get("Test.Cancelled"), ImapTestLevel.Warning, Loc.Get("Test.Imap.CancelledDetail")));
        }
        catch (Exception ex) when (ex is IOException or ProtocolException or System.Net.Sockets.SocketException or ServiceNotConnectedException)
        {
            steps.Add(new(Loc.Get("Test.Generic"), ImapTestLevel.Failed, ex.Message));
        }
        finally
        {
            if (testFolder is not null)
            {
                try
                {
                    if (testFolder.IsOpen) await testFolder.CloseAsync(false, CancellationToken.None).ConfigureAwait(false);
                    await testFolder.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
                    steps.Add(new(Loc.Get("Test.Cleanup"), ImapTestLevel.Ok, Loc.Get("Test.Imap.CleanedUp")));
                }
                catch (Exception ex) when (ex is ImapCommandException or IOException or ProtocolException or ServiceNotConnectedException)
                {
                    steps.Add(new(Loc.Get("Test.Cleanup"), ImapTestLevel.Warning, Loc.Format("Test.Imap.CleanupFailed", testFolder.Name, ex.Message)));
                }
            }
            if (client.IsConnected) await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
        }
        return steps;
    }
}
