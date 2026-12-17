using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Not live: needs no Outlook. Regression tests for the store identification found by the live run.</summary>
public sealed class StoreIdentificationUnitTests
{
    [Theory]
    [InlineData("")]                      // measured: an Exchange store reports FilePath = "" (not null)
    [InlineData("   ")]
    [InlineData("C:\\a\0b.pst")]          // invalid path characters
    public void SamePath_NeverThrows_AndNeverMatches_ForInvalidOrEmptyPaths(string path)
    {
        Assert.False(OutlookComSession.SamePath(path, @"C:\mail\archiv.pst"));
    }

    [Fact]
    public void SamePath_IgnoresCaseAndRedundantSegments()
    {
        Assert.True(OutlookComSession.SamePath(@"C:\Mail\.\Archiv.PST", @"c:\mail\archiv.pst"));
        Assert.False(OutlookComSession.SamePath(@"C:\mail\other.pst", @"C:\mail\archiv.pst"));
    }

    [Fact]
    public void UndatedFilter_IsADaslIsNullFilterOnDeliveryTime()
    {
        Assert.StartsWith("@SQL=", OutlookComSession.UndatedFilter);
        Assert.Contains("0x0E060040", OutlookComSession.UndatedFilter);
        Assert.EndsWith("IS NULL", OutlookComSession.UndatedFilter);
    }
}
