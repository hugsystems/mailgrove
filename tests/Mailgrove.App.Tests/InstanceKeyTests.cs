using Mailgrove.App.Services.Integration;
using Mailgrove.Links;

namespace Mailgrove.App.Tests;

public class InstanceKeyTests
{
    [Fact]
    public void Normal_run_uses_the_main_key()
    {
        Assert.Equal(AppIdentity.InstanceKeyMain, InstanceKey.For(demo: false, dataDir: null));
        Assert.Equal(AppIdentity.InstanceKeyMain, InstanceKey.For(demo: false, dataDir: "  "));
    }

    [Fact]
    public void Demo_has_its_own_key_which_differs_from_the_real_one()
    {
        Assert.Equal(AppIdentity.InstanceKeyDemo, InstanceKey.For(demo: true, dataDir: null));
        Assert.NotEqual(InstanceKey.For(false, null), InstanceKey.For(true, null));
        // demo wins over a data directory
        Assert.Equal(AppIdentity.InstanceKeyDemo, InstanceKey.For(demo: true, dataDir: @"C:\x"));
    }

    [Fact]
    public void A_data_directory_run_gets_a_key_per_directory_ignoring_case_and_trailing_slash()
    {
        var a = InstanceKey.For(false, @"C:\Temp\Daten");
        Assert.StartsWith(InstanceKey.DataDirPrefix, a);
        Assert.Equal(a, InstanceKey.For(false, @"c:\temp\daten\"));
        Assert.NotEqual(a, InstanceKey.For(false, @"C:\Temp\Andere"));
        Assert.NotEqual(AppIdentity.InstanceKeyMain, a);
    }

    [Fact]
    public void A_capture_run_never_shares_a_key()
    {
        Assert.NotEqual(InstanceKey.For(true, null, capture: true, processId: 1), InstanceKey.For(true, null, capture: true, processId: 2));
        Assert.NotEqual(AppIdentity.InstanceKeyDemo, InstanceKey.For(true, null, capture: true, processId: 1));
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, "", false)]
    [InlineData(true, null, true)]
    [InlineData(false, @"C:\x", true)]
    public void Isolated_runs_do_not_touch_the_users_registry(bool demo, string? dir, bool isolated)
    {
        Assert.Equal(isolated, InstanceKey.IsIsolatedRun(demo, dir));
    }
}
