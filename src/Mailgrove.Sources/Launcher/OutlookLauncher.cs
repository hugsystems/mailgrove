using System.Diagnostics;
using System.Text.RegularExpressions;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using Microsoft.Win32;

namespace Mailgrove.Sources.Launcher;

/// <summary>System calls of the launcher, replaceable in tests.</summary>
internal interface ILauncherPlatform
{
    bool IsClassicOutlookAvailable { get; }
    string? OutlookExePath { get; }
    /// <summary>Session.OpenSharedItem(path).Display() on an STA thread.</summary>
    void DisplayMsgViaCom(string path);
    void Start(ProcessStartInfo info);
}

/// <summary>
/// Opens an archived message in classic Outlook: .msg via COM (OpenSharedItem + Display),
/// .eml via "outlook.exe /eml", otherwise with the default app. The file is unpacked to
/// %TEMP%\Mailgrove\open\&lt;sha&gt;.&lt;ext&gt;.
/// </summary>
public sealed class OutlookLauncher : IOutlookLauncher
{
    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private readonly Func<string, CancellationToken, Task<Stream>> _open;
    private readonly ILauncherPlatform _platform;
    private readonly string _openDir;

    public OutlookLauncher(IArchiveStore store)
        : this((sha, ct) => store.OpenAsync(sha, ct))
    {
    }

    public OutlookLauncher(Func<string, CancellationToken, Task<Stream>> openArchived)
        : this(openArchived, new WindowsLauncherPlatform(), null)
    {
    }

    internal OutlookLauncher(Func<string, CancellationToken, Task<Stream>> openArchived, ILauncherPlatform platform, string? openDir,
        MailTempFiles? tempFiles = null)
    {
        _open = openArchived;
        _platform = platform;
        _openDir = openDir ?? Path.Combine(MailTempFiles.DefaultRoot, "open");
        _tempFiles = tempFiles ?? MailTempFiles.Shared;
    }

    private readonly MailTempFiles _tempFiles;

    public bool IsClassicOutlookAvailable => _platform.IsClassicOutlookAvailable;

    public async Task OpenAsync(string sha256, CancellationToken ct)
    {
        // The hash becomes part of a file name: only accept exactly 64 lower-case hex digits.
        if (sha256 is null || !Sha256Pattern.IsMatch(sha256))
            throw new ArgumentException("Invalid SHA-256 (expected 64 lower-case hex characters).", nameof(sha256));

        Directory.CreateDirectory(_openDir);
        var path = await UnpackAsync(sha256, ct).ConfigureAwait(false);
        var isMsg = path.EndsWith(".msg", StringComparison.OrdinalIgnoreCase);

        if (_platform.IsClassicOutlookAvailable)
        {
            try
            {
                if (isMsg)
                {
                    _platform.DisplayMsgViaCom(path);
                    return;
                }
                if (_platform.OutlookExePath is { } exe)
                {
                    _platform.Start(new ProcessStartInfo(exe) { Arguments = $"/eml \"{path}\"", UseShellExecute = false });
                    return;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException or TimeoutException)
            {
                // Fall through to the default app.
            }
        }

        _platform.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private async Task<string> UnpackAsync(string sha256, CancellationToken ct)
    {
        await using var source = await _open(sha256, ct).ConfigureAwait(false);

        // Detect the format by magic bytes (.msg = OLE compound file); the archive stores raw bytes.
        var header = new byte[OleMagic.Length];
        var read = 0;
        while (read < header.Length)
        {
            var n = await source.ReadAsync(header.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
        }
        var ext = read == OleMagic.Length && header.AsSpan().SequenceEqual(OleMagic) ? "msg" : "eml";
        var final = Path.Combine(_openDir, $"{sha256}.{ext}");
        var tmp = final + "." + Guid.NewGuid().ToString("N") + ".part";

        try
        {
            await using (var target = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await target.WriteAsync(header.AsMemory(0, read), ct).ConfigureAwait(false);
                await source.CopyToAsync(target, 81920, ct).ConfigureAwait(false);
            }
            File.Move(tmp, final, overwrite: true);
        }
        catch (IOException) when (File.Exists(final))
        {
            // Target still open in Outlook from an earlier call: the content is identical (hash-named), reuse it.
            TryDelete(tmp);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
        _tempFiles.Track(final);   // unencrypted mail content: removed when the app ends (or after a day at the next start)
        return final;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal sealed class WindowsLauncherPlatform : ILauncherPlatform
{
    private const string AppPathsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE";

    public string? OutlookExePath
    {
        get
        {
            foreach (var (hive, view) in new[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64),
            })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey(AppPathsKey);
                    var value = key?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var path = value.Trim().Trim('"');
                        if (File.Exists(path)) return path;
                    }
                }
                catch (System.Security.SecurityException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }
    }

    public bool IsClassicOutlookAvailable
    {
        get
        {
            // The new Outlook does not register the Outlook.Application ProgID; classic Outlook does.
            using var progId = Registry.ClassesRoot.OpenSubKey(@"Outlook.Application\CLSID");
            return progId is not null && OutlookExePath is not null;
        }
    }

    public void DisplayMsgViaCom(string path)
    {
        using var sta = new StaThread("Mailgrove.OutlookOpen");
        sta.Invoke(() =>
        {
            var type = Type.GetTypeFromProgID("Outlook.Application")
                ?? throw new InvalidOperationException("Classic Outlook is not installed.");
            dynamic app = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Could not start Outlook.");
            dynamic session = app.Session;
            dynamic item = session.OpenSharedItem(path);
            item.Display();
        }, TimeSpan.FromSeconds(60));
    }

    public void Start(ProcessStartInfo info) => Process.Start(info)?.Dispose();
}
