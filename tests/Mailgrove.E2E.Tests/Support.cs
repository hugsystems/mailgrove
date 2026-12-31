using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Mailgrove.Contracts;
using MimeKit;
using Xunit;

namespace Mailgrove.E2E.Tests;

/// <summary>Is a working Docker daemon available? Evaluated once.</summary>
internal static class Docker
{
    public static readonly bool Available = Probe();

    private static bool Probe()
    {
        // CI on Windows runners: Docker is there but cannot run the Linux GreenMail image, so the job switches the container tests off.
        if (Environment.GetEnvironmentVariable("MAILGROVE_E2E_NO_DOCKER") == "1") return false;
        // A busy PC needs more than a minute for the answer now and then. Giving up early would skip the tests as if there were no Docker.
        try { return Run("info --format {{.ServerVersion}}", 180_000).ExitCode == 0; }
        catch { return false; }
    }

    public static (int ExitCode, string Output) Run(string args, int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo("docker", args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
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

public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!Docker.Available) Skip = "Docker is not available; the end-to-end test needs a GreenMail container.";
    }
}

/// <summary>One GreenMail container with two throw-away test users (random passwords, loopback only).</summary>
internal sealed class GreenMail : IDisposable
{
    public const string UserA = "e2e-a";
    public const string UserB = "e2e-b";
    private readonly string _container;

    public int ImapPort { get; }
    public string PasswordA { get; } = "pw-" + Guid.NewGuid().ToString("N")[..12];
    public string PasswordB { get; } = "pw-" + Guid.NewGuid().ToString("N")[..12];

    private GreenMail(string container, int imapPort) { _container = container; ImapPort = imapPort; }

    public static async Task<GreenMail> StartAsync()
    {
        var imap = Docker.FreePort();
        var smtp = Docker.FreePort();
        var name = "mailgrove-e2e-greenmail-" + Guid.NewGuid().ToString("N")[..8];
        var gm = new GreenMail(name, imap);
        var (code, output) = Docker.Run(
            $"run -d --rm --name {name} -p 127.0.0.1:{imap}:3143 -p 127.0.0.1:{smtp}:3025 " +
            "-e GREENMAIL_OPTS=\"-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 " +
            $"-Dgreenmail.users={UserA}:{gm.PasswordA}@localhost,{UserB}:{gm.PasswordB}@localhost\" greenmail/standalone");
        if (code != 0) throw new InvalidOperationException("GreenMail could not be started: " + output);

        var deadline = DateTime.UtcNow.AddSeconds(90);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var c = await gm.ConnectAsync(UserA);
                await c.DisconnectAsync(true);
                return gm;
            }
            catch (Exception ex) { last = ex; await Task.Delay(500); }
        }
        gm.Dispose();
        throw new InvalidOperationException("GreenMail did not become ready: " + last?.Message);
    }

    public string Password(string user) => user == UserA ? PasswordA : PasswordB;

    public async Task<ImapClient> ConnectAsync(string user)
    {
        var c = new ImapClient();
        await c.ConnectAsync("127.0.0.1", ImapPort, SecureSocketOptions.None);
        await c.AuthenticateAsync(user, Password(user));
        return c;
    }

    /// <summary>Messages per folder path ("INBOX", "Rechnungen", "Projekte/Dachbau") of one user.</summary>
    public async Task<Dictionary<string, int>> FolderCountsAsync(string user)
    {
        using var c = await ConnectAsync(user);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        async Task Walk(IMailFolder folder, string path)
        {
            if (!folder.Attributes.HasFlag(FolderAttributes.NoSelect))
            {
                await folder.OpenAsync(FolderAccess.ReadOnly);
                result[path] = folder.Count;
                await folder.CloseAsync();
            }
            foreach (var sub in await folder.GetSubfoldersAsync(false))
                await Walk(sub, path.Length == 0 ? sub.Name : path + "/" + sub.Name);
        }
        await Walk(c.Inbox, "INBOX");
        var root = c.GetFolder(c.PersonalNamespaces[0]);
        foreach (var f in await root.GetSubfoldersAsync(false))
            if (!f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
                await Walk(f, f.Name);
        await c.DisconnectAsync(true);
        return result;
    }

    public async Task<IMailFolder> EnsureFolderAsync(ImapClient c, string path)
    {
        if (path.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) return c.Inbox;
        IMailFolder current = c.GetFolder(c.PersonalNamespaces[0]);
        foreach (var segment in path.Split('/'))
        {
            var existing = (await current.GetSubfoldersAsync(false)).FirstOrDefault(f => f.Name.Equals(segment, StringComparison.OrdinalIgnoreCase));
            current = existing ?? (await current.CreateAsync(segment, true))!;
        }
        return current;
    }

    public async Task AppendAsync(string user, IEnumerable<Seed> seeds)
    {
        using var c = await ConnectAsync(user);
        foreach (var group in seeds.GroupBy(s => s.Folder))
        {
            var folder = await EnsureFolderAsync(c, group.Key);
            await folder.OpenAsync(FolderAccess.ReadWrite);
            foreach (var s in group)
                await folder.AppendAsync(MimeMessage.Load(new MemoryStream(s.Raw)), MessageFlags.None, s.Date);
            await folder.CloseAsync();
        }
        await c.DisconnectAsync(true);
    }

    public void Dispose()
    {
        Docker.Run($"stop -t 2 {_container}", 60_000);   // --rm removes it
    }
}

/// <summary>A synthetic test mail and what the search is expected to find in it. No real mail data.</summary>
internal sealed record Seed(string Account, string Folder, string Subject, string FromName, string FromAddress, string Body,
    bool Html, bool Attachment, bool InlineImage, DateTimeOffset Date, string MessageId, byte[] Raw)
{
    /// <summary>Words of subject, sender and body, lower case without diacritics (like the index tokenizer, ß stays).</summary>
    public HashSet<string> Words(bool includeSender = true)
    {
        var text = Subject + " " + Body + (includeSender ? " " + FromName + " " + FromAddress : "");
        return Regex.Matches(Fold(text), @"[\p{L}\p{N}]+").Select(m => m.Value).ToHashSet();
    }

    public static string Fold(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}

internal static class SeedFactory
{
    private static readonly string[] Subjects =
        ["Rechnung März Müller", "Größenänderung der Bestellung", "Übergabeprotokoll Dachbau", "Angebot Süßwaren Königsberg", "Grüße aus Köln"];
    private static readonly (string Name, string Address)[] Senders =
        [("Max Mustermann", "max.mustermann@example.test"), ("Anna Beispiel", "anna.beispiel@example.test"), ("Buchhaltung Lieferant", "buchhaltung@lieferant.example")];

    public static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    /// <param name="age">Selects the Date: Old (&gt; 1 year), Mid, Recent.</param>
    public static Seed Make(string account, string folder, int n, string age, string extraWord = "", int bodyKb = 0)
    {
        var subject = Subjects[n % Subjects.Length];
        var (name, address) = Senders[n % Senders.Length];
        var body = $"Guten Tag, anbei die Unterlagen zu Vorgang {account}-{n}. " + (n % 3 == 0 ? "Müller & Söhne GmbH. " : "") +
                   (extraWord.Length > 0 ? extraWord + " " : "") + "Mit freundlichen Grüßen";
        if (bodyKb > 0) body += "\n" + string.Join(' ', Enumerable.Range(0, bodyKb * 1024 / 8).Select(i => "fülltext" + (i * 7919 + n) % 997));
        var now = DateTimeOffset.UtcNow;
        var date = age switch
        {
            "old" => now.AddDays(-(520 + n % 200)),
            "mid" => now.AddDays(-(90 + n % 100)),
            _ => now.AddDays(-(1 + n % 20)),
        };
        date = new DateTimeOffset(date.Year, date.Month, date.Day, 10, n % 60, 0, TimeSpan.Zero);
        var html = n % 5 == 0;
        var attachment = n % 7 == 0;
        var inline = html && n % 10 == 0;
        var messageId = $"{Guid.NewGuid():N}@e2e.example.test";

        var m = new MimeMessage();
        m.From.Add(new MailboxAddress(name, address));
        m.To.Add(new MailboxAddress("Test", $"{account}@localhost"));
        m.Subject = subject;
        m.Date = date;
        m.MessageId = messageId;
        var b = new BodyBuilder { TextBody = body };
        if (html)
        {
            b.HtmlBody = $"<html><body><p>{WebUtility.HtmlEncode(body.Split('\n')[0])}</p>" +
                         (inline ? "<p><img src=\"cid:logo-e2e\"></p>" : "") +
                         "<p><img src=\"https://tracker.example.invalid/pixel.gif\"></p></body></html>";
            if (inline) b.LinkedResources.Add("logo.png", TinyPng(), ContentType.Parse("image/png")).ContentId = "logo-e2e";
        }
        if (attachment)
        {
            var bytes = new byte[20_000];
            new Random(n).NextBytes(bytes);
            b.Attachments.Add($"unterlagen-{n}.pdf", bytes, ContentType.Parse("application/pdf"));
        }
        m.Body = b.ToMessageBody();
        using var ms = new MemoryStream();
        m.WriteTo(ms);
        return new Seed(account, folder, subject, name, address, body.Split('\n')[0], html, attachment, inline, date, messageId, ms.ToArray());
    }

    public static string Sha256(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
}

internal sealed record AgentResult(int ExitCode, string Stdout, string Stderr)
{
    public string All => Stdout + Stderr;

    public long Number(string pattern)
    {
        var m = Regex.Match(All, pattern);
        if (!m.Success) throw new InvalidOperationException($"'{pattern}' not found in the agent output:\n{All}");
        return long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}

/// <summary>Runs Mailgrove.Agent.exe as a separate process with an isolated data directory.</summary>
internal static class AgentCli
{
    public static string Exe { get; } = FindExe();

    private static string FindExe() => FindExe(AppContext.BaseDirectory);

    /// <summary>
    /// 1. next to the test assembly (the agent is copied there when the test project references it), 2. the artifacts layout
    /// (<c>&lt;ArtifactsPath&gt;/bin/Mailgrove.Agent/&lt;config&gt;[_rid]/</c>, also an external ArtifactsPath), 3. the old walk-up to Mailgrove.sln.
    /// </summary>
    internal static string FindExe(string baseDirectory)
    {
        var dir = new DirectoryInfo(baseDirectory);
        var beside = Path.Combine(dir.FullName, "Mailgrove.Agent.exe");
        // only a complete copy counts: the apphost alone (what a project reference leaves here) cannot start without its dll
        if (File.Exists(beside) && File.Exists(Path.ChangeExtension(beside, ".dll"))) return beside;

        // artifacts: <root>/bin/<project>/<pivot>/: the test assembly sits in bin/Mailgrove.E2E.Tests/<pivot>, the agent in bin/Mailgrove.Agent/<pivot...>
        var pivot = dir.Name;
        var bin = dir.Parent?.Parent;
        if (bin is { Name: "bin" } && Directory.Exists(Path.Combine(bin.FullName, "Mailgrove.Agent")))
        {
            var cfg = pivot.Split('_')[0];
            var found = new DirectoryInfo(Path.Combine(bin.FullName, "Mailgrove.Agent")).EnumerateDirectories()
                .Where(d => d.Name.Split('_')[0].Equals(cfg, StringComparison.OrdinalIgnoreCase))
                .Select(d => Path.Combine(d.FullName, "Mailgrove.Agent.exe"))
                .Where(e => File.Exists(e) && File.Exists(Path.ChangeExtension(e, ".dll"))).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (found is not null) return found;
        }

        var root = dir;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Mailgrove.sln"))) root = root.Parent;
        if (root is null) throw new InvalidOperationException("Mailgrove.Agent.exe not found next to the tests or in an artifacts layout, and Mailgrove.sln not found above them.");
        var legacyCfg = baseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        // A build with -p:Platform=x64 writes to bin\x64\<cfg>, one without to bin\<cfg>: the newer exe is the one just built.
        var legacyBin = Path.Combine(root.FullName, "src", "Mailgrove.Agent", "bin");
        var exe = new[] { Path.Combine(legacyBin, legacyCfg, "net8.0", "win-x64", "Mailgrove.Agent.exe"), Path.Combine(legacyBin, "x64", legacyCfg, "net8.0", "win-x64", "Mailgrove.Agent.exe") }
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        return exe ?? throw new FileNotFoundException("Agent not built under " + legacyBin);
    }

    public static ProcessStartInfo StartInfo(string dataDir, params string[] args)
    {
        var psi = new ProcessStartInfo(Exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--lang"); psi.ArgumentList.Add("en");   // the tests read the English output
        psi.Environment[AppSettings.DataDirEnvironmentVariable] = dataDir;
        psi.Environment["MAILGROVE_NO_SCHEDULER"] = "1";
        return psi;
    }

    public static async Task<AgentResult> RunAsync(string dataDir, params string[] args)
    {
        using var p = Start(StartInfo(dataDir, args));
        var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        if (!p.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            p.Kill(true);
            throw new TimeoutException($"Agent '{string.Join(' ', args)}' ran longer than 5 minutes.");
        }
        return new AgentResult(p.ExitCode, await o, await e);
    }

    public static async Task<long> SearchCountAsync(string dataDir, string query) =>
        (await RunAsync(dataDir, "search", query)).Number(@"(\d+) results in");

    private static readonly List<(int Id, DateTime StartTime)> Started = [];

    /// <summary>Starts an agent and remembers it. Every agent of these tests is started here.</summary>
    public static Process Start(ProcessStartInfo info)
    {
        var p = Process.Start(info)!;
        try { lock (Started) Started.Add((p.Id, p.StartTime)); }
        catch (InvalidOperationException) { /* it has ended already */ }
        return p;
    }

    /// <summary>
    /// The agents that this test run has started and that still run. Never one of somebody else: the PC can run the agent of the user, or those of another test run, and the tests end what is in
    /// this list. A number that Windows has given to another process since does not count (the time of the start is another one).
    /// </summary>
    public static Process[] Running()
    {
        lock (Started)
            return Started.Select(s =>
            {
                try { return Process.GetProcessById(s.Id) is { HasExited: false } p && p.StartTime == s.StartTime ? p : null; }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
            }).OfType<Process>().ToArray();
    }
}

/// <summary>Chooses the archive "share": the SMB admin share over loopback if it works without changing the system, else a local folder.</summary>
internal static class ShareChooser
{
    private const string Prefix = "mailgrove-e2e-share";

    public static (string Path, bool Smb, string Note) Choose(string localFallbackRoot)
    {
        var scratch = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        try
        {
            if (Directory.Exists(scratch) && Path.GetPathRoot(scratch) is { Length: 3 } root && root[1] == ':')
            {
                // Every run has a folder of its own. A common one was deleted by the next run as a leftover, also while another one was still working in it.
                var parent = $@"\\localhost\{root[0]}$\{scratch[3..]}";
                var unc = $@"{parent}\{Prefix}-{Guid.NewGuid().ToString("N")[..8]}";
                // Leftovers of our own (kept for screenshots, or aborted), when no run can be using them any more.
                foreach (var stale in Directory.GetDirectories(parent, Prefix + "*").Where(d => DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) > TimeSpan.FromDays(2)))
                    try { Directory.Delete(stale, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                // Prove: create folder, write + rename + delete a file, rename the folder itself (needed for the "share gone" step).
                Directory.CreateDirectory(unc);
                var probe = Path.Combine(unc, "probe.tmp");
                File.WriteAllText(probe, "x");
                File.Move(probe, probe + ".ok");
                File.Delete(probe + ".ok");
                var moved = unc + "-probe-moved";
                Directory.Move(unc, moved);
                Directory.Move(moved, unc);
                return (unc, true, "SMB admin share over loopback was writable and renamable");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var local = Path.Combine(localFallbackRoot, "share");
            return (local, false, $"SMB path not usable ({ex.GetType().Name}: {ex.Message}); local folder, SMB untested");
        }
        var fallback = Path.Combine(localFallbackRoot, "share");
        return (fallback, false, "SMB path does not exist; local folder, SMB untested");
    }
}
