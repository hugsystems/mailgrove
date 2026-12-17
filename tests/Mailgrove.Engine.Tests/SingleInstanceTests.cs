using Mailgrove.Engine;

namespace Mailgrove.Engine.Tests;

public class SingleInstanceTests
{
    [Fact]
    public void SecondAcquire_Fails_UntilFirstIsReleased()
    {
        var name = @"Local\Mailgrove.Test." + Guid.NewGuid().ToString("N");

        var first = SingleInstance.TryAcquire(name);
        Assert.NotNull(first);
        Assert.Null(SingleInstance.TryAcquire(name));

        first!.Dispose();
        using var again = SingleInstance.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task Release_WorksFromAnotherThread()
    {
        var name = @"Local\Mailgrove.Test." + Guid.NewGuid().ToString("N");
        var lockHandle = SingleInstance.TryAcquire(name)!;

        await Task.Run(lockHandle.Dispose);

        using var again = SingleInstance.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void DefaultName_IsGlobalRunMutex()
    {
        Assert.Equal(@"Global\Mailgrove.Run", SingleInstance.DefaultName);
    }
}
