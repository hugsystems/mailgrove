using System.Dynamic;
using System.Runtime.InteropServices;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// Regression: a delivery report (ReportItem) in an Outlook store has no "To". Reading it through late binding threw
/// RuntimeBinderException and stopped the whole account ("'System.__ComObject' does not contain a definition for 'To'").
/// </summary>
public sealed class ComReadTests
{
    [Fact]
    public void A_missing_member_reads_as_no_value_instead_of_throwing()
    {
        dynamic report = new ExpandoObject();      // like a ReportItem: Subject yes, To no
        report.Subject = "Undeliverable: Hello";

        Assert.Equal("Undeliverable: Hello", ComRead.Optional<string>(() => (string?)report.Subject));
        Assert.Null(ComRead.Optional<string>(() => (string?)report.To));
        Assert.Null(ComRead.Optional<int?>(() => (int)report.Attachments.Count));
    }

    [Fact]
    public void An_unset_com_property_reads_as_no_value()
    {
        Assert.Null(ComRead.Optional<string>(() => throw new COMException("property not set")));
    }

    [Fact]
    public void Other_errors_are_not_swallowed()
    {
        Assert.Throws<TimeoutException>(() => ComRead.Optional<string>(() => throw new TimeoutException()));
    }
}
