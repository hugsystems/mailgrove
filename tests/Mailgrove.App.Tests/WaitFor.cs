namespace Mailgrove.App.Tests;

/// <summary>Waits until a condition holds, with a deadline, instead of sleeping for a fixed time.</summary>
internal static class WaitFor
{
    public static async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for: " + what);
            await Task.Delay(5);
        }
    }

    /// <summary>Asserts a condition stays false for a short time (negative checks cannot be event-driven).</summary>
    public static async Task StaysFalseAsync(Func<bool> condition, TimeSpan duration)
    {
        var until = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < until)
        {
            Assert.False(condition());
            await Task.Delay(5);
        }
    }
}
