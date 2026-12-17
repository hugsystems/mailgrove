using Mailgrove.App.Services.Real;
using Xunit;

namespace Mailgrove.App.Tests;

public class U2ImportSkippedTests
{
    [Theory]
    [InlineData("pst1: Inbox/Berichte [4711]: Item damaged", "Inbox/Berichte [4711]", "Item damaged")]
    [InlineData("Inbox [12]: boom: really", "Inbox [12]", "boom: really")]
    public void An_item_error_becomes_item_and_reason(string entry, string item, string reason)
    {
        var s = ImportSkippedParser.Parse(entry);
        Assert.Equal(item, s.Item);
        Assert.Equal(reason, s.Reason);
    }

    [Fact]
    public void A_source_notice_loses_its_account_and_marker()
    {
        var s = ImportSkippedParser.Parse("pst1: Notice: 3 items without a date skipped");
        Assert.Equal("3 items without a date skipped", s.Item);
        Assert.Equal("", s.Reason);
    }

    [Fact]
    public void Other_text_stays_as_it_is()
    {
        var s = ImportSkippedParser.Parse("something odd");
        Assert.Equal("something odd", s.Item);
        Assert.Equal("", s.Reason);
    }
}
