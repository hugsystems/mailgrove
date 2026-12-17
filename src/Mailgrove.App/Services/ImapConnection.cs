using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace Mailgrove.App.Services;

/// <summary>
/// How the connection is encrypted. Mailgrove (Sources) decides by port: 993 with encryption = TLS from the first byte,
/// any other port with encryption = STARTTLS, so <see cref="SslTls"/> belongs to port 993 and <see cref="StartTls"/> to the others (usually 143).
/// </summary>
public enum ImapSecurity { SslTls, StartTls, None }

/// <summary>What the user typed for an IMAP server (account or storage target).</summary>
public sealed record ImapEndpoint(string Host, int Port, ImapSecurity Security, string User, string Password);

/// <summary>Result of "Check connection": <see cref="Text"/> is one clear sentence for the user, <see cref="Detail"/> the technical message.</summary>
public sealed record ImapCheckResult(bool Ok, string Text, string? Detail = null);

/// <summary>Connects to an IMAP server and logs in (nothing is read or changed). Fake in demo mode and tests.</summary>
public interface IImapConnectionTester
{
    Task<ImapCheckResult> CheckAsync(ImapEndpoint endpoint, CancellationToken ct);
}

/// <summary>Texts for the typical failures: host, port, encryption, certificate, login.</summary>
public static class ImapErrorTexts
{
    public static string PortHint => L10n.Get("Imap.PortHint");

    public static ImapCheckResult Describe(Exception ex, ImapEndpoint e)
    {
        var server = $"{e.Host}:{e.Port}";
        switch (ex)
        {
            case SslHandshakeException:
                return new(false, L10n.Format("Imap.Certificate", e.Host), Inner(ex));
            case MailKit.Security.AuthenticationException:
                return new(false, L10n.Get("Imap.LoginRefused"), Inner(ex));
            case ImapProtocolException or ProtocolException:
                return new(false, L10n.Format("Imap.NotImap", server, PortHint), Inner(ex));
            case SocketException s:
                return Socket(s, e);
            case TimeoutException:
                return Timeout(e);
            case OperationCanceledException:
                return Timeout(e);
            case System.Security.Authentication.AuthenticationException:
                return new(false, L10n.Format("Imap.TlsFailed", e.Host, PortHint), Inner(ex));
            case IOException { InnerException: SocketException inner }:
                return Socket(inner, e);
            case ServiceNotConnectedException or ServiceNotAuthenticatedException:
                return new(false, L10n.Format("Imap.Closed", server), Inner(ex));
            default:
                return new(false, L10n.Format("Imap.Failed", server, Inner(ex)), ex.GetType().Name);
        }
    }

    private static ImapCheckResult Socket(SocketException s, ImapEndpoint e) => s.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData =>
            new(false, L10n.Format("Imap.HostNotFound", e.Host), Inner(s)),
        SocketError.ConnectionRefused =>
            new(false, L10n.Format("Imap.Refused", e.Host, e.Port, PortHint), Inner(s)),
        SocketError.TimedOut => Timeout(e),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown =>
            new(false, L10n.Format("Imap.Unreachable", e.Host), Inner(s)),
        _ => new(false, L10n.Format("Imap.Failed", $"{e.Host}:{e.Port}", Inner(s)), s.SocketErrorCode.ToString()),
    };

    private static ImapCheckResult Timeout(ImapEndpoint e) =>
        new(false, L10n.Format("Imap.Timeout", $"{e.Host}:{e.Port}"));

    private static string Inner(Exception ex) => (ex.InnerException ?? ex).Message;
}

/// <summary>MailKit: connect with the chosen encryption, log in, disconnect. 20 seconds at most.</summary>
public sealed class MailKitImapConnectionTester : IImapConnectionTester
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static SecureSocketOptions Options(ImapEndpoint e) => e.Security switch
    {
        ImapSecurity.None => SecureSocketOptions.None,
        ImapSecurity.SslTls => SecureSocketOptions.SslOnConnect,
        _ => SecureSocketOptions.StartTls,
    };

    public async Task<ImapCheckResult> CheckAsync(ImapEndpoint e, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var client = new ImapClient { Timeout = (int)Timeout.TotalMilliseconds };
            await client.ConnectAsync(e.Host, e.Port, Options(e), timeout.Token).ConfigureAwait(false);
            await client.AuthenticateAsync(e.User, e.Password, timeout.Token).ConfigureAwait(false);
            await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            return new ImapCheckResult(true, L10n.Format("Imap.Ok", e.Host));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return ImapErrorTexts.Describe(ex, e);
        }
    }
}

/// <summary>Demo mode: succeeds, except for hosts that contain "error" (shows the error line).</summary>
public sealed class FakeImapConnectionTester : IImapConnectionTester
{
    public async Task<ImapCheckResult> CheckAsync(ImapEndpoint e, CancellationToken ct)
    {
        await Task.Delay(300, ct);
        return e.Host.Contains("error", StringComparison.OrdinalIgnoreCase) || e.Host.Contains("fehler", StringComparison.OrdinalIgnoreCase)   // L10n-DATA: both demo trigger words
            ? ImapErrorTexts.Describe(new MailKit.Security.AuthenticationException("fake"), e)
            : new ImapCheckResult(true, L10n.Format("Imap.Ok", e.Host));
    }
}
