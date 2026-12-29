using System.Collections.Concurrent;
using Mailgrove.Localization;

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
    private volatile string? _faultedStep;   // the step that ran into the time limit: later calls fail fast and name it

    public StaThread(string name)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <param name="step">Names the call for the timeout message ("next item in "Inbox/Projects""). Called only when the call times out, on the caller's thread.</param>
    public T Invoke<T>(Func<T> work, TimeSpan? timeout = null, Func<string>? step = null)
    {
        if (_faulted)
            throw new TimeoutException(Loc.Format("Source.ComFaulted", _faultedStep ?? Loc.Get("Step.Unnamed")));
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
        }
        catch (InvalidOperationException) when (_queue.IsAddingCompleted)
        {
            // The session was dropped (Outlook gone while exporting) and a folder cursor is released afterwards: it expects this type.
            throw new ObjectDisposedException(nameof(StaThread));
        }

        var limit = timeout ?? DefaultTimeout;
        // WaitOne instead of Task.Wait so that exceptions are not wrapped in AggregateException.
        if (!((IAsyncResult)tcs.Task).AsyncWaitHandle.WaitOne(limit))
        {
            _faulted = true;
            string name;
            try { name = step?.Invoke() ?? Loc.Get("Step.Unnamed"); }
            catch (Exception) { name = Loc.Get("Step.Unnamed"); }   // naming the step must never hide the timeout
            _faultedStep = name;
            throw new TimeoutException(Loc.Format("Source.ComTimeout", limit.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture), name));
        }
        return tcs.Task.GetAwaiter().GetResult();
    }

    public void Invoke(Action work, TimeSpan? timeout = null, Func<string>? step = null) =>
        Invoke<object?>(() => { work(); return null; }, timeout, step);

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
