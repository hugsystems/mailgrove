namespace Mailgrove.Engine;

/// <summary>
/// Cross-process run lock backed by a named mutex. A mutex is thread-affine, so it is owned by a dedicated
/// thread that releases it on <see cref="Dispose"/>; this makes the lock safe to use across await points.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultName = @"Global\Mailgrove.Run";

    private readonly ManualResetEventSlim _release = new(false);
    private readonly Thread _owner;
    private int _disposed;

    private SingleInstance(Thread owner) => _owner = owner;

    /// <summary>Returns null if another instance holds the lock. Falls back to Local\ if Global\ is not permitted.</summary>
    public static SingleInstance? TryAcquire(string? name = null)
    {
        name ??= DefaultName;
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SingleInstance? instance = null;
        var thread = new Thread(() => Own(name, acquired, () => instance!._release))
        {
            IsBackground = true,
            Name = "Mailgrove.SingleInstance",
        };
        instance = new SingleInstance(thread);
        thread.Start();
        if (acquired.Task.GetAwaiter().GetResult()) return instance;
        instance._release.Dispose();
        return null;
    }

    private static void Own(string name, TaskCompletionSource<bool> acquired, Func<ManualResetEventSlim> release)
    {
        Mutex? mutex = null;
        try
        {
            mutex = CreateMutex(name);
            bool owned;
            try { owned = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owned = true; } // previous owner crashed: lock is ours
            acquired.TrySetResult(owned);
            if (!owned) return;
            release().Wait();
            mutex.ReleaseMutex();
        }
        catch (Exception ex)
        {
            acquired.TrySetException(ex);
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    private static Mutex CreateMutex(string name)
    {
        try
        {
            return new Mutex(false, name);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                   && name.StartsWith(@"Global\", StringComparison.OrdinalIgnoreCase))
        {
            return new Mutex(false, @"Local\" + name[@"Global\".Length..]);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _release.Set();
        _owner.Join(TimeSpan.FromSeconds(5));
        _release.Dispose();
    }
}
