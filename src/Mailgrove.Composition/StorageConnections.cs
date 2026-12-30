using Mailgrove.Localization;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

/// <summary>Windows network connection API (mpr.dll) behind an interface so tests can run without a real share.</summary>
public interface ISmbApi
{
    /// <summary>Connects to <paramref name="shareRoot"/> (\\server\share) without a drive letter. Returns the Win32 error code, 0 = ok.</summary>
    int AddConnection(string shareRoot, string? user, string? password);
    /// <summary>Drops the connection again. Returns the Win32 error code, 0 = ok.</summary>
    int CancelConnection(string shareRoot);
}

/// <summary>WNetAddConnection2 / WNetCancelConnection2 with RESOURCETYPE_DISK and no local name (no drive letter).</summary>
public sealed class Win32SmbApi : ISmbApi
{
    private const int ResourceTypeDisk = 1;
    private const int ConnectTemporary = 0x4;

    public int AddConnection(string shareRoot, string? user, string? password)
    {
        var resource = new NetResource { dwType = ResourceTypeDisk, lpLocalName = null, lpRemoteName = shareRoot, lpProvider = null };
        return WNetAddConnection2W(ref resource, password, user, ConnectTemporary);
    }

    public int CancelConnection(string shareRoot) => WNetCancelConnection2W(shareRoot, 0, false);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetAddConnection2W(ref NetResource netResource, string? password, string? userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetCancelConnection2W(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);
}

/// <summary>Plain-language texts for the Win32 errors a share connection ends with. Never contains the password.</summary>
public static class SmbErrors
{
    public static string Translate(int code, string path) => code switch
    {
        0 => Loc.Get("Conn.Connected"),
        5 => Loc.Format("Conn.AccessDenied", path),
        53 => Loc.Format("Conn.PathNotFound", path),
        67 => Loc.Format("Conn.ShareNotFound", path),
        86 => Loc.Get("Conn.WrongPassword"),
        1203 or 1222 => Loc.Get("Conn.NoNetwork"),
        1219 => Loc.Get("Conn.OtherCredentials"),
        1231 => Loc.Format("Conn.ServerUnreachable", path),
        1311 or 1355 => Loc.Get("Conn.NoDomain"),
        1326 => Loc.Get("Conn.LoginFailed"),
        1327 => Loc.Get("Conn.Restricted"),
        1331 => Loc.Get("Conn.Disabled"),
        1909 => Loc.Get("Conn.Locked"),
        2220 => Loc.Get("Conn.UnknownUser"),
        _ => Loc.Format("Conn.WindowsError", code, new Win32Exception(code).Message),
    };
}

/// <summary>Outcome of getting one storage target ready (connected, folder present).</summary>
public sealed record StoragePreparation(StorageTarget Target, bool Ready, string? Message)
{
    /// <summary>The folder was missing and has been created just now.</summary>
    public bool Created { get; init; }
}

/// <summary>
/// Makes storage targets reachable before anything touches them: SMB targets with a Credential Manager entry are connected
/// without a drive letter (works in the scheduled run, no mapped drive needed), local and share folders are created when
/// their parent exists. Connections are only dropped again if this instance established them (an existing Windows
/// connection of the user is never touched). The password is read from the credential store at connect time and never logged or kept.
/// </summary>
public sealed class StorageConnections : IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private readonly ICredentialStore _credentials;
    private readonly ISmbApi _api;
    private readonly object _gate = new();
    private readonly HashSet<string> _established = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (StorageTarget Target, DateTime At)> _failed = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private readonly Func<string, bool> _exists;
    private readonly string? _localDataDir;

    /// <param name="exists">Folder check; tests replace it so no network is touched. Default: Directory.Exists with a timeout.</param>
    /// <param name="localDataDir">Where this PC remembers the archives it has worked with; the missing folder of a known archive is not created again.</param>
    public StorageConnections(ICredentialStore credentials, ISmbApi? api = null, Func<string, bool>? exists = null, string? localDataDir = null)
    {
        _localDataDir = localDataDir;
        _credentials = credentials;
        _api = api ?? new Win32SmbApi();
        _exists = exists ?? (p => Exists(p, ProbeTimeout));
    }

    /// <summary>The share roots this instance connected (for tests and diagnostics).</summary>
    public IReadOnlyCollection<string> Established
    {
        get { lock (_gate) return _established.ToList(); }
    }

    public IReadOnlyList<StoragePreparation> Prepare(IEnumerable<StorageTarget> targets)
    {
        var result = new List<StoragePreparation>();
        foreach (var t in targets) result.Add(PrepareOne(t));
        return result;
    }

    /// <summary>
    /// Real connection check of an IMAP target (connect and log in) for the status display; <see cref="PrepareOne"/> only checks the settings
    /// and the stored login. Pack targets are answered by <see cref="PrepareOne"/> alone.
    /// </summary>
    public async Task<StoragePreparation> CheckReachableAsync(StorageTarget target, TimeSpan timeout, CancellationToken ct = default)
    {
        // PrepareOne touches the file system / SMB and can block, so it never runs on the caller's (UI) thread.
        var prep = await Task.Run(() => PrepareOne(target, createFolder: false), ct).ConfigureAwait(false);
        if (!prep.Ready || !target.IsImap) return prep;
        var options = StoreTargets.ToStoreTarget(target, _credentials).Imap!;
        var (ok, error) = await ImapStoreTester.ProbeAsync(options, timeout, ct).ConfigureAwait(false);
        return ok ? prep : new StoragePreparation(target, false, error ?? Loc.Get("Analysis.ImapUnreachable"));
    }

    /// <summary>Synchronous form of <see cref="CheckReachableAsync"/> for the agent and CLI. Never call it on the UI thread.</summary>
    public StoragePreparation CheckReachable(StorageTarget target, TimeSpan timeout) =>
        CheckReachableAsync(target, timeout).GetAwaiter().GetResult();

    /// <summary>Tries again for targets that could not be prepared earlier (at most every 30 s per target).</summary>
    public void RetryFailed()
    {
        List<StorageTarget> due;
        lock (_gate)
            due = _failed.Values.Where(v => DateTime.UtcNow - v.At >= RetryAfter).Select(v => v.Target).ToList();
        foreach (var t in due) PrepareOne(t);
    }

    /// <param name="createFolder">false = only connect and check (status display); true = also create a missing folder (before archiving).</param>
    public StoragePreparation PrepareOne(StorageTarget target, bool createFolder = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var path = target.Path.Trim();
        StoragePreparation Fail(string message)
        {
            lock (_gate) _failed[target.Id] = (target, DateTime.UtcNow);
            return new StoragePreparation(target, false, message);
        }

        // IMAP (A3): no folder, no share; the connection is made by the store when it writes. Only the settings are checked here.
        if (target.IsImap)
        {
            if (StorageValidation.FirstProblem(target) is { } problem) return Fail(problem);
            if (_credentials.Read(target.CredentialTarget!) is null)
                return Fail(Loc.Get("Conn.CredentialsMissing"));
            lock (_gate) _failed.Remove(target.Id);
            return new StoragePreparation(target, true, null);
        }

        if (string.IsNullOrWhiteSpace(path)) return Fail(Loc.Get("Conn.NoPath"));

        if (target.Kind == StorageKind.SmbShare && !string.IsNullOrWhiteSpace(target.CredentialTarget))
        {
            var root = ShareRoot(path);
            if (root is null) return Fail(Loc.Format("Conn.NotUnc", path));

            // An existing connection (the user's own Windows logon) is used as it is: not touched, not dropped.
            if (!_exists(root))
            {
                var cred = _credentials.Read(target.CredentialTarget!);
                if (cred is null)
                    return Fail(Loc.Get("Conn.CredentialsMissing"));
                var code = _api.AddConnection(root, cred.Value.User, cred.Value.Secret);
                if (code != 0) return Fail(SmbErrors.Translate(code, root));
                lock (_gate) _established.Add(root);
            }
        }

        var created = false;
        if (!_exists(path))
        {
            if (!createFolder) return Fail(Loc.Format("Conn.FolderNotFound", path));
            // The archive was here before: the folder was moved or renamed, or its drive is missing. An empty one in its place would be a second archive.
            if (_localDataDir is not null && PackArchiveStore.KnowsArchive(path, _localDataDir)) return Fail(Loc.Format("Conn.ArchiveFolderGone", path));
            // Folder missing: create it if its parent is there (never a share, never a whole path on a dead server).
            try
            {
                var parent = Path.GetDirectoryName(path.TrimEnd('\\', '/'));
                if (target.Kind == StorageKind.LocalFolder || (parent is { Length: > 0 } && _exists(parent)))
                {
                    Directory.CreateDirectory(path);
                    created = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Fail(Loc.Format("Conn.FolderNotCreated", path, ex.Message));
            }
            if (!_exists(path))
                return Fail(Loc.Format("Conn.FolderNotFound", path));
        }

        lock (_gate) _failed.Remove(target.Id);
        return new StoragePreparation(target, true, null) { Created = created };
    }

    /// <summary>\\server\share from \\server\share\sub\folder; null if the path is not a UNC path with a share.</summary>
    public static string? ShareRoot(string path)
    {
        var p = path.Trim();
        if (!p.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = p[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? null : @"\\" + parts[0] + @"\" + parts[1];
    }

    /// <summary>Directory.Exists on a dead UNC path can block for a long time, so it runs with a timeout.</summary>
    public static bool Exists(string path, TimeSpan timeout)
    {
        var probe = Task.Run(() => Directory.Exists(path));
        return probe.Wait(timeout) && probe.Result;
    }

    /// <summary>Like <see cref="Exists"/> without blocking the caller while the (possibly dead) network path answers.</summary>
    public static async Task<bool> ExistsAsync(string path, TimeSpan timeout)
    {
        try { return await Task.Run(() => Directory.Exists(path)).WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
    }

    public void Dispose()
    {
        List<string> toDrop;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            toDrop = _established.ToList();
            _established.Clear();
        }
        // Only what we connected ourselves.
        foreach (var root in toDrop) _api.CancelConnection(root);
    }
}
