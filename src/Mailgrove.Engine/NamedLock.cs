using System.Security.Cryptography;
using System.Text;

namespace Mailgrove.Engine;

/// <summary>
/// A machine-wide lock by name (a named mutex) around a read-modify-write of one file, for writers in different processes (agent, app, CLI).
/// The name is derived from the kind and the full path, so each file has its own lock. If the lock cannot be had in time the caller goes on
/// without it: the file operations underneath stay safe on their own (exclusive open, atomic replace); the lock only avoids lost updates.
/// </summary>
internal sealed class NamedLock : IDisposable
{
    private Mutex? _mutex;

    private NamedLock(Mutex? mutex) => _mutex = mutex;

    public static NamedLock Acquire(string kind, string path, TimeSpan timeout)
    {
        Mutex? mutex = null;
        try
        {
            var full = Path.GetFullPath(path).ToLowerInvariant();
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..24];
            mutex = new Mutex(false, "Mailgrove." + kind + "." + id);
            try
            {
                if (mutex.WaitOne(timeout)) return new NamedLock(mutex);
            }
            catch (AbandonedMutexException) { return new NamedLock(mutex); }   // the previous owner died; we own it now
            mutex.Dispose();
            return new NamedLock(null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException or ArgumentException or PlatformNotSupportedException)
        {
            mutex?.Dispose();
            return new NamedLock(null);
        }
    }

    public void Dispose()
    {
        var m = Interlocked.Exchange(ref _mutex, null);
        if (m is null) return;
        try { m.ReleaseMutex(); } catch (ApplicationException) { /* not ours */ }
        m.Dispose();
    }
}
