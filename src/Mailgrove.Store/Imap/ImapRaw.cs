using System.Security.Cryptography;
using System.Text;

namespace Mailgrove.Store;

/// <summary>
/// Connection data of an IMAP storage target as the store sees it. The password is not part of it: <see cref="Credentials"/> is called
/// at connect time (Credential Manager) and its result is never kept or logged.
/// </summary>
/// <param name="User">Login name; null = the user that comes with the credentials.</param>
/// <param name="BaseFolder">Top-level folder on the server ("Mailgrove", or nested "Archiv/Mailgrove").</param>
public sealed record ImapStoreOptions(string Host, int Port, bool Ssl, string? User, string BaseFolder, Func<(string User, string Secret)?> Credentials)
{
    /// <summary>Test aid: accept any server certificate (never set by the app).</summary>
    public bool AcceptAnyCertificate { get; init; }
}

/// <summary>One copy of a message that belongs in an IMAP folder: (hash, account, folder). A message in two folders is two deliveries.</summary>
internal sealed record ImapDelivery(string Sha256, string AccountId, string FolderPath, DateTimeOffset? Date, long? Size, bool IsMsg, string? Subject = null);

/// <summary>The bytes of the IMAP copy: the header line and the hash of what is sent (without it).</summary>
internal static class ImapRaw
{
    public const string HashHeader = "X-Mailgrove-Sha256";

    /// <summary>Prepends <c>X-Mailgrove-Sha256: &lt;hash&gt;</c> to a copy of the mail. The bytes of <paramref name="original"/> follow unchanged.</summary>
    public static byte[] WithHashHeader(ReadOnlySpan<byte> original, string sha256)
    {
        var header = Encoding.ASCII.GetBytes($"{HashHeader}: {sha256}\r\n");
        var result = new byte[header.Length + original.Length];
        header.CopyTo(result, 0);
        original.CopyTo(result.AsSpan(header.Length));
        return result;
    }

    /// <summary>
    /// If the message starts with our header line: its hash value and the offset where the original begins. The first line is ours,
    /// even when the original already carried the same header (a mailbox written by Mailgrove that is archived again).
    /// </summary>
    public static bool TryReadHashHeader(ReadOnlySpan<byte> data, out string? sha256, out int originalOffset)
    {
        sha256 = null;
        originalOffset = 0;
        var prefix = Encoding.ASCII.GetBytes(HashHeader + ":");
        if (data.Length < prefix.Length || !data[..prefix.Length].SequenceEqual(prefix)) return false;
        var lineEnd = data.IndexOf((byte)'\n');
        if (lineEnd < 0) return false;
        var line = data[prefix.Length..lineEnd];
        if (!line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
        sha256 = Encoding.ASCII.GetString(line).Trim().ToLowerInvariant();
        originalOffset = lineEnd + 1;
        return true;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>The same bytes with every line break as CRLF (a server may store lines that way); only used to tell "content equal" from "damaged".</summary>
    public static byte[] NormalizeLineBreaks(ReadOnlySpan<byte> data)
    {
        var result = new List<byte>(data.Length + 64);
        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (b == (byte)'\n' && (i == 0 || data[i - 1] != (byte)'\r')) result.Add((byte)'\r');
            result.Add(b);
        }
        return result.ToArray();
    }
}

/// <summary>Folder names on the IMAP server: <c>&lt;base&gt;/&lt;account&gt;/&lt;original folder&gt;</c>, cleaned for the server's separator.</summary>
internal static class ImapFolderNames
{
    /// <summary>
    /// The logical path segments below the personal namespace, independent of the server: <c>base…, account name, original folder…</c>.
    /// Characters that would break a folder name ('/', '\', the IMAP wildcards '*' and '%', control characters) become '_';
    /// an empty segment becomes "_". The server's own separator is replaced later, per connection (<see cref="ForServer"/>).
    /// </summary>
    public static IReadOnlyList<string> Segments(string baseFolder, string accountName, string folderPath)
    {
        var list = new List<string>();
        foreach (var s in baseFolder.Split('/', StringSplitOptions.RemoveEmptyEntries)) list.Add(Clean(s));
        list.Add(Clean(accountName));
        foreach (var s in folderPath.Split('/', StringSplitOptions.RemoveEmptyEntries)) list.Add(Clean(s));
        return list;
    }

    /// <summary>The key of a folder in the local state: the segments joined with '/'.</summary>
    public static string LogicalPath(IEnumerable<string> segments) => string.Join('/', segments);

    public static string Clean(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
            sb.Append(char.IsControl(c) || c is '/' or '\\' or '*' or '%' ? '_' : c);
        var result = sb.ToString().Trim().TrimEnd('.');
        return result.Length == 0 || result is "." or ".." ? "_" : result;
    }

    /// <summary>A segment as it is created on a server with this hierarchy separator (a '.' in the name would split the folder there).</summary>
    public static string ForServer(string segment, char serverSeparator) => segment.Replace(serverSeparator, '_');
}
