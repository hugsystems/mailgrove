using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine.Tests;

public sealed class U1ImportTextsTests
{
    private static string En(ImportEstimate? e) { using (Loc.Scope("en")) return ImportTexts.Estimate(e); }
    private static string De(ImportEstimate? e) { using (Loc.Scope("de")) return ImportTexts.Estimate(e); }

    [Fact]
    public void Estimate_ReadsAsARange()
    {
        var e = new ImportEstimate(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15));
        Assert.Equal("about 10–15 minutes", En(e));
        Assert.Equal("etwa 10–15 Minuten", De(e));
    }

    [Fact]
    public void Estimate_ShortAndUnknownAndLong()
    {
        Assert.Equal("less than a minute", En(new ImportEstimate(TimeSpan.Zero, TimeSpan.FromMinutes(1))));
        Assert.Equal("weniger als eine Minute", De(new ImportEstimate(TimeSpan.Zero, TimeSpan.FromMinutes(1))));
        Assert.Equal("about 1–3 minutes", En(new ImportEstimate(TimeSpan.Zero, TimeSpan.FromMinutes(3))));   // never "0–3"
        Assert.Equal("not known yet", En(null));
        Assert.Equal("noch nicht bekannt", De(null));
        Assert.Equal("about 1.5–3 hours", En(new ImportEstimate(TimeSpan.FromMinutes(90), TimeSpan.FromHours(3))));
        Assert.Equal("etwa 1,5–3 Stunden", De(new ImportEstimate(TimeSpan.FromMinutes(90), TimeSpan.FromHours(3))));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(65, "1:05")]
    [InlineData(3725, "1:02:05")]
    public void Clock_IsShort(int seconds, string expected) => Assert.Equal(expected, ImportTexts.Clock(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Size_UsesBinaryUnits()
    {
        using (Loc.Scope("en"))
        {
            Assert.Equal("512 B", ImportTexts.Size(512));
            Assert.Equal("1.5 MB", ImportTexts.Size(1_572_864));
            Assert.Equal("2.0 GB", ImportTexts.Size(2L * 1024 * 1024 * 1024));
        }
    }
}
