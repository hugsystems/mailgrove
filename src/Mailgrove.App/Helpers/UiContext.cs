namespace Mailgrove.App.Helpers;

/// <summary>Marshals callbacks to the thread that created the object (UI thread). Runs inline when there is no context (tests).</summary>
public sealed class UiContext
{
    private readonly SynchronizationContext? _ctx = SynchronizationContext.Current;

    public void Post(Action action)
    {
        if (_ctx is null || SynchronizationContext.Current == _ctx) action();
        else _ctx.Post(_ => action(), null);
    }
}
