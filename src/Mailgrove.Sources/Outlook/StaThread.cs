using System.Collections.Concurrent;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Dedicated STA thread for COM work. Every call is marshalled onto it and has a timeout.
/// A timed-out call cannot be aborted (Outlook may be blocked by a dialog): the thread is then considered
/// faulted and every further call fails fast instead of piling up.
/// </summary>
internal sealed class StaThread : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private volatile bool _faulted;

    public StaThread(string name)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public T Invoke<T>(Func<T> work, TimeSpan? timeout = null)
    {
        if (_faulted)
            throw new TimeoutException("A previous Outlook COM call timed out; the session is unusable.");
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });

        var limit = timeout ?? DefaultTimeout;
        // WaitOne instead of Task.Wait so that exceptions are not wrapped in AggregateException.
        if (!((IAsyncResult)tcs.Task).AsyncWaitHandle.WaitOne(limit))
        {
            _faulted = true;
            throw new TimeoutException($"Outlook COM call did not finish within {limit.TotalSeconds:0} s.");
        }
        return tcs.Task.GetAwaiter().GetResult();
    }

    public void Invoke(Action work, TimeSpan? timeout = null) =>
        Invoke<object?>(() => { work(); return null; }, timeout);

    private void Loop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
            work();
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (!_faulted)
            _thread.Join(TimeSpan.FromSeconds(5));
    }
}
