namespace Mailgrove.Engine;

/// <summary>
/// Hands every report on at once, on the thread that made it. <see cref="Progress{T}"/> does not do that without a synchronization context: it uses the thread pool, so that reports come out of
/// order, several at the same time, and even after the work has ended (a late one would overwrite the final state of a run).
/// </summary>
public sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
