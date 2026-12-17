namespace Mailgrove.App.Helpers;

/// <summary>
/// Debounced, serialized auto-save: every <see cref="Touch"/> restarts the delay, the save runs once after the last change,
/// never two at the same time, and a change that arrives during a save is saved right after it.
/// <see cref="FlushAsync"/> saves at once (tests, closing the window).
/// </summary>
public sealed class AutoSaver : IDisposable
{
    private readonly Func<Task> _save;
    private readonly Action<Action> _post;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private ITimer? _timer;
    private bool _dirty;
    private bool _disposed;

    /// <param name="save">Does the actual save; handles its own errors (shows them inline).</param>
    /// <param name="post">Runs an action on the UI thread (the timer fires on a pool thread). Null = inline.</param>
    /// <param name="time">Clock for the debounce delay; tests pass a manual one. Null = the system clock.</param>
    public AutoSaver(Func<Task> save, TimeSpan delay, Action<Action>? post = null, TimeProvider? time = null)
    {
        _save = save;
        _time = time ?? TimeProvider.System;
        Delay = delay;
        _post = post ?? (a => a());
    }

    public TimeSpan Delay { get; set; }

    /// <summary>A change is waiting for the delay or for the running save.</summary>
    public bool IsDirty { get { lock (_lock) return _dirty; } }

    public void Touch()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _dirty = true;
            _timer?.Dispose();
            _timer = _time.CreateTimer(_ => _post(() => _ = RunAsync()), null, Delay, Timeout.InfiniteTimeSpan);
        }
    }

    public async Task FlushAsync()
    {
        lock (_lock) { _timer?.Dispose(); _timer = null; }
        await RunAsync();
    }

    private async Task RunAsync()
    {
        await _gate.WaitAsync();
        try
        {
            while (true)
            {
                lock (_lock)
                {
                    if (!_dirty) return;
                    _dirty = false;
                }
                await _save();
            }
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        lock (_lock) { _disposed = true; _timer?.Dispose(); _timer = null; }
    }
}
