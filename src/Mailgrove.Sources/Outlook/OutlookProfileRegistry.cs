using System.Text;
using Mailgrove.Contracts;
using Microsoft.Win32;

namespace Mailgrove.Sources.Outlook;

/// <summary>One registry key as far as the reader needs it. Read-only; faked in tests (no registry writes anywhere).</summary>
internal interface IRegistryNode : IDisposable
{
    IReadOnlyList<string> SubKeyNames { get; }
    IRegistryNode? OpenSubKey(string name);
    object? GetValue(string name);
}

internal sealed class WindowsRegistryNode(RegistryKey key) : IRegistryNode
{
    public IReadOnlyList<string> SubKeyNames => key.GetSubKeyNames();
    public IRegistryNode? OpenSubKey(string name) => key.OpenSubKey(name, writable: false) is { } k ? new WindowsRegistryNode(k) : null;
    public object? GetValue(string name) => key.GetValue(name);
    public void Dispose() => key.Dispose();

    /// <summary>HKCU\Software\Microsoft\Office\&lt;version&gt;\Outlook, read-only; null when absent.</summary>
    public static IRegistryNode? OpenOutlookRoot(string officeVersion = "16.0") =>
        Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Office\{officeVersion}\Outlook", writable: false) is { } k ? new WindowsRegistryNode(k) : null;
}

/// <summary>IMAP server data of an account as stored in the Outlook profile (no password).</summary>
internal sealed record ProfileImapAccount(string Profile, string? Email, string? AccountName, ImapServerInfo? Server);

/// <summary>
/// Reads IMAP account data from the Outlook profile:
/// <c>HKCU\Software\Microsoft\Office\16.0\Outlook\Profiles\&lt;profile&gt;\9375CFF0413111d3B88A00104B2A6676\&lt;n&gt;</c> with the values
/// <c>Email</c>, <c>Account Name</c>, <c>IMAP Server</c>, <c>IMAP Port</c>, <c>IMAP User</c>, <c>IMAP Use SSL</c>. Strings are
/// often REG_BINARY UTF-16 (null terminated). Passwords ("IMAP Password", "POP3 Password") are never read.
/// </summary>
internal static class OutlookProfileRegistry
{
    public const string AccountsKey = "9375CFF0413111d3B88A00104B2A6676";   // the public, fixed name of the account key in every Outlook profile; not a secret (gitleaks:allow)

    public static IReadOnlyList<ProfileImapAccount> ReadImapAccounts(IRegistryNode? outlookRoot, string? onlyProfile = null)
    {
        var result = new List<ProfileImapAccount>();
        if (outlookRoot is null) return result;
        using var profiles = outlookRoot.OpenSubKey("Profiles");
        if (profiles is null) return result;
        foreach (var profile in profiles.SubKeyNames)
        {
            if (onlyProfile is not null && !string.Equals(profile, onlyProfile, StringComparison.OrdinalIgnoreCase)) continue;
            using var pk = profiles.OpenSubKey(profile);
            using var accounts = pk?.OpenSubKey(AccountsKey);
            if (accounts is null) continue;
            foreach (var name in accounts.SubKeyNames)
            {
                using var a = accounts.OpenSubKey(name);
                if (a is null) continue;
                var host = ReadString(a, "IMAP Server");
                if (string.IsNullOrWhiteSpace(host)) continue;   // POP3, Exchange, or an unrelated key
                var port = ReadInt(a, "IMAP Port") ?? 0;
                var ssl = ReadInt(a, "IMAP Use SSL");
                // Outlook leaves IMAP Port/Use SSL out when the defaults apply (993 + SSL); 143 without SSL is stored explicitly.
                var useSsl = ssl is { } v ? v != 0 : port != 143;
                if (port <= 0) port = useSsl ? 993 : 143;
                result.Add(new ProfileImapAccount(profile, ReadString(a, "Email"), ReadString(a, "Account Name"),
                    new ImapServerInfo(host.Trim(), port, useSsl, ReadString(a, "IMAP User"))));
            }
        }
        return result;
    }

    /// <summary>Name of the default profile (value "DefaultProfile"), if set.</summary>
    public static string? ReadDefaultProfile(IRegistryNode? outlookRoot) => outlookRoot is null ? null : ReadString(outlookRoot, "DefaultProfile");

    internal static string? ReadString(IRegistryNode node, string name) => node.GetValue(name) switch
    {
        string s => Clean(s),
        byte[] b => Clean(Decode(b)),
        _ => null,
    };

    internal static int? ReadInt(IRegistryNode node, string name) => node.GetValue(name) switch
    {
        int i => i,
        long l => (int)l,
        byte[] { Length: 4 } b => BitConverter.ToInt32(b, 0),
        string s when int.TryParse(s, out var i) => i,
        _ => null,
    };

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        // UTF-16LE when the bytes look like it (every second byte 0 for ASCII text), otherwise ANSI/UTF-8.
        var looksUtf16 = bytes.Length >= 2 && bytes.Length % 2 == 0 && bytes.Where((_, i) => i % 2 == 1).Count(x => x == 0) >= bytes.Length / 4;
        return looksUtf16 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
    }

    private static string? Clean(string s)
    {
        var t = s.TrimEnd('\0').Trim();
        return t.Length == 0 ? null : t;
    }
}
