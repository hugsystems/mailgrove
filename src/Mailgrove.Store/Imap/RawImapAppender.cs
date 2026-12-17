using Mailgrove.Localization;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Mailgrove.Store;

/// <summary>The server answered a command with NO or BAD (refused this mail: too big, over quota, folder not writable, …).</summary>
public sealed class ImapRefusedException(string message) : Exception(message);

/// <summary>
/// The one IMAP command MailKit cannot do for us: <c>APPEND</c> of the <b>exact bytes</b> of a mail. MailKit's APPEND takes a parsed
/// <c>MimeMessage</c> and writes it back out, which may normalize the mail (line ends, folding, boundaries); an archive copy has to be
/// byte-identical to the original. This is a small, separate IMAP connection (TLS or STARTTLS, <c>AUTHENTICATE PLAIN</c> or
/// <c>LOGIN</c>) that only logs in and appends, with a synchronizing literal (works with and without LITERAL+). Everything else
/// (folders, reading back, verifying) stays with MailKit.
/// </summary>
internal sealed class RawImapAppender : IAsyncDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(5);
    private static readonly Encoding Latin1 = Encoding.Latin1;

    private readonly TcpClient _tcp;
    private Stream _stream;
    private readonly byte[] _read = new byte[8192];
    private int _readPos, _readLen;
    private int _tag;
    private HashSet<string> _capabilities = new(StringComparer.OrdinalIgnoreCase);

    private RawImapAppender(TcpClient tcp, Stream stream)
    {
        _tcp = tcp;
        _stream = stream;
    }

    public static async Task<RawImapAppender> ConnectAsync(ImapStoreOptions o, string user, string secret, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(20));
                await tcp.ConnectAsync(o.Host, o.Port, connect.Token).ConfigureAwait(false);
            }
            Stream stream = tcp.GetStream();
            var implicitTls = o.Ssl && o.Port == 993;
            if (implicitTls) stream = await UpgradeAsync(stream, o, ct).ConfigureAwait(false);
            var appender = new RawImapAppender(tcp, stream);
            try
            {
                var greeting = await appender.ReadLineAsync(ct).ConfigureAwait(false);
                if (!greeting.StartsWith("* OK", StringComparison.OrdinalIgnoreCase) && !greeting.StartsWith("* PREAUTH", StringComparison.OrdinalIgnoreCase))
                    throw new IOException(Loc.Get("Imap.BadGreeting"));
                if (o.Ssl && !implicitTls)
                {
                    await appender.CommandAsync("STARTTLS", ct).ConfigureAwait(false);
                    appender._stream = await UpgradeAsync(appender._stream, o, ct).ConfigureAwait(false);
                    appender._readPos = appender._readLen = 0;
                }
                await appender.LoginAsync(user, secret, ct).ConfigureAwait(false);
                return appender;
            }
            catch
            {
                await appender.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<Stream> UpgradeAsync(Stream inner, ImapStoreOptions o, CancellationToken ct)
    {
        RemoteCertificateValidationCallback? validate = o.AcceptAnyCertificate ? (_, _, _, _) => true : null;
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false, validate);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = o.Host }, ct).ConfigureAwait(false);
        return ssl;
    }

    private async Task LoginAsync(string user, string secret, CancellationToken ct)
    {
        var caps = await CommandAsync("CAPABILITY", ct).ConfigureAwait(false);
        _capabilities = ParseCapabilities(caps.Untagged);
        if (_capabilities.Contains("AUTH=PLAIN"))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + user + "\0" + secret));
            var tag = NextTag();
            if (_capabilities.Contains("SASL-IR"))
            {
                await WriteLineAsync($"{tag} AUTHENTICATE PLAIN {token}", ct).ConfigureAwait(false);
            }
            else
            {
                await WriteLineAsync($"{tag} AUTHENTICATE PLAIN", ct).ConfigureAwait(false);
                await ReadContinuationAsync(tag, ct).ConfigureAwait(false);
                await WriteLineAsync(token, ct).ConfigureAwait(false);
            }
            var done = await ReadTaggedAsync(tag, ct).ConfigureAwait(false);
            if (!done.Ok) throw new ImapRefusedException(Loc.Format("Imap.WriteLoginRefused", done.Text));
            return;
        }
        if (_capabilities.Contains("LOGINDISABLED"))
            throw new ImapRefusedException(Loc.Get("Imap.LoginDisabled"));
        var login = await CommandAsync($"LOGIN {Quote(user)} {Quote(secret)}", ct, allowFailure: true).ConfigureAwait(false);
        if (!login.Ok) throw new ImapRefusedException(Loc.Format("Imap.WriteLoginRefused", login.Text));
    }

    private static HashSet<string> ParseCapabilities(IEnumerable<string> untagged)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in untagged)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 2 && parts[0] == "*" && parts[1].Equals("CAPABILITY", StringComparison.OrdinalIgnoreCase))
                foreach (var p in parts.Skip(2)) set.Add(p);
        }
        return set;
    }

    /// <summary>Appends the message and returns the UIDVALIDITY and UID from the APPENDUID response code (UIDPLUS), or null if the server does not send it.</summary>
    public async Task<(uint Validity, uint Uid)?> AppendAsync(string mailboxFullName, bool seen, DateTimeOffset? internalDate, byte[] message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        var token = timeout.Token;
        try
        {
            var tag = NextTag();
            var command = new StringBuilder($"{tag} APPEND {Quote(EncodeMailbox(mailboxFullName))}");
            if (seen) command.Append(" (\\Seen)");
            if (internalDate is { } d) command.Append(" \"").Append(FormatDate(d)).Append('"');
            command.Append(" {").Append(message.Length.ToString(CultureInfo.InvariantCulture)).Append('}');
            await WriteLineAsync(command.ToString(), token).ConfigureAwait(false);
            await ReadContinuationAsync(tag, token).ConfigureAwait(false);
            await _stream.WriteAsync(message, token).ConfigureAwait(false);
            await WriteLineAsync("", token).ConfigureAwait(false);
            var done = await ReadTaggedAsync(tag, token).ConfigureAwait(false);
            if (!done.Ok) throw new ImapRefusedException(done.Text);
            return ParseAppendUid(done.Text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(Loc.Get("Imap.StoppedAnswering"));
        }
    }

    internal static (uint Validity, uint Uid)? ParseAppendUid(string text)
    {
        var i = text.IndexOf("[APPENDUID ", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var end = text.IndexOf(']', i);
        if (end < 0) return null;
        var parts = text[(i + "[APPENDUID ".Length)..end].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var v)
               && uint.TryParse(parts[1].Split(',')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var u) ? (v, u) : null;
    }

    private static string FormatDate(DateTimeOffset d) =>
        d.UtcDateTime.ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " +0000";

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>Modified UTF-7 (RFC 3501 5.1.3): printable ASCII as it is, '&amp;' as "&amp;-", everything else as base64 of UTF-16BE.</summary>
    internal static string EncodeMailbox(string name)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < name.Length)
        {
            var c = name[i];
            if (c >= 0x20 && c <= 0x7e)
            {
                sb.Append(c == '&' ? "&-" : c.ToString());
                i++;
                continue;
            }
            var j = i;
            while (j < name.Length && !(name[j] >= 0x20 && name[j] <= 0x7e)) j++;
            var bytes = Encoding.BigEndianUnicode.GetBytes(name[i..j]);
            sb.Append('&').Append(Convert.ToBase64String(bytes).TrimEnd('=').Replace('/', ',')).Append('-');
            i = j;
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------------------------- protocol plumbing

    private sealed record Tagged(bool Ok, string Text, List<string> Untagged);

    private string NextTag() => "m" + (++_tag).ToString(CultureInfo.InvariantCulture);

    private async Task<Tagged> CommandAsync(string command, CancellationToken ct, bool allowFailure = false)
    {
        var tag = NextTag();
        await WriteLineAsync($"{tag} {command}", ct).ConfigureAwait(false);
        var result = await ReadTaggedAsync(tag, ct).ConfigureAwait(false);
        if (!result.Ok && !allowFailure) throw new ImapRefusedException(result.Text);
        return result;
    }

    private async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await _stream.WriteAsync(Latin1.GetBytes(line + "\r\n"), ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task ReadContinuationAsync(string tag, CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line.StartsWith('+')) return;
            if (line.StartsWith(tag + " ", StringComparison.Ordinal))
                throw new ImapRefusedException(line[(tag.Length + 1)..]);
            // untagged line (e.g. an EXISTS): ignore
        }
    }

    private async Task<Tagged> ReadTaggedAsync(string tag, CancellationToken ct)
    {
        var untagged = new List<string>();
        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line.StartsWith(tag + " ", StringComparison.Ordinal))
            {
                var rest = line[(tag.Length + 1)..];
                return new Tagged(rest.StartsWith("OK", StringComparison.OrdinalIgnoreCase), rest, untagged);
            }
            untagged.Add(line);
        }
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>(128);
        while (true)
        {
            if (_readPos >= _readLen)
            {
                _readLen = await _stream.ReadAsync(_read, ct).ConfigureAwait(false);
                _readPos = 0;
                if (_readLen == 0) throw new IOException(Loc.Get("Imap.ConnectionEnded"));
            }
            var b = _read[_readPos++];
            if (b == (byte)'\n')
            {
                if (line.Count > 0 && line[^1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                return Latin1.GetString(line.ToArray());
            }
            line.Add(b);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_tcp.Connected)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await WriteLineAsync($"{NextTag()} LOGOUT", cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
        _stream.Dispose();
        _tcp.Dispose();
    }
}
