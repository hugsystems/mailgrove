using System.Dynamic;
using System.Runtime.InteropServices;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>Which date an Outlook item gets, and the guarded property reads (late binding: a missing member throws, like in the real COM object).</summary>
public sealed class OutlookDatesTests
{
    private static readonly DateTime Received = new(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private static readonly DateTime Delivery = new(2024, 3, 4, 5, 6, 0, DateTimeKind.Utc);
    private static readonly DateTime Sent = new(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc);
    private static readonly DateTime Created = new(2018, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly DateTime NoDate = new(4501, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Pick_PrefersReceived_ThenDelivery_ThenSentOn_ThenCreated()
    {
        Assert.Equal(new DateTimeOffset(Received), OutlookDates.Pick(Received, Delivery, Sent, Created));
        Assert.Equal(new DateTimeOffset(Delivery), OutlookDates.Pick(null, Delivery, Sent, Created));
        Assert.Equal(new DateTimeOffset(Sent), OutlookDates.Pick(null, null, Sent, Created));
        Assert.Equal(new DateTimeOffset(Created), OutlookDates.Pick(null, null, null, Created));
        Assert.Null(OutlookDates.Pick(null, null, null, null));
    }

    [Fact]
    public void Pick_TreatsYear4501AsNoDate_AtEveryStep()
    {
        Assert.Equal(new DateTimeOffset(Sent), OutlookDates.Pick(NoDate, NoDate, Sent, Created));
        Assert.Equal(new DateTimeOffset(Created), OutlookDates.Pick(NoDate, NoDate, NoDate, Created));
        Assert.Null(OutlookDates.Pick(NoDate, NoDate, NoDate, NoDate));
        Assert.Equal(new DateTimeOffset(new DateTime(3999, 12, 31, 0, 0, 0, DateTimeKind.Utc)), OutlookDates.Pick(new DateTime(3999, 12, 31, 0, 0, 0, DateTimeKind.Utc), null, null, null));
        Assert.Null(OutlookDates.Pick(new DateTime(4000, 1, 1), null, null, null));
    }

    [Fact]
    public void PickReceived_NeverFallsBackToSentOrCreated()
    {
        Assert.Null(OutlookDates.PickReceived(NoDate, null));
        Assert.Equal(new DateTimeOffset(Delivery), OutlookDates.PickReceived(NoDate, Delivery));
    }

    // ---- ReceivedOf on a late-bound item without ReceivedTime (a ReportItem) -----------------------------

    private static dynamic Report(Func<string, object?>? properties = null, params (string Name, object Value)[] members)
    {
        IDictionary<string, object?> item = new ExpandoObject();       // a missing member throws RuntimeBinderException, like a ReportItem
        item["Class"] = 46;
        foreach (var (name, value) in members) item[name] = value;
        if (properties is not null)
        {
            IDictionary<string, object?> accessor = new ExpandoObject();
            accessor["GetProperty"] = new Func<string, object?>(properties);
            item["PropertyAccessor"] = accessor;
        }
        return item;
    }

    [Fact]
    public void ReceivedOf_ReportItemWithoutReceivedTime_UsesTheDeliveryTime()
    {
        var item = Report(tag => tag.EndsWith("0x0E060040") ? Delivery : throw new COMException("not set", unchecked((int)0x8004010F)));

        Assert.Equal(new DateTimeOffset(Delivery), OutlookComSession.ReceivedOf(item, allowFallback: false));
    }

    [Fact]
    public void ReceivedOf_ReportItemWithoutReceivedTimeAndDeliveryTime_IsUndatedUnlessFallbackIsAllowed()
    {
        var item = Report(_ => throw new COMException("not set", unchecked((int)0x8004010F)), ("SentOn", Sent), ("CreationTime", Created));

        Assert.Null(OutlookComSession.ReceivedOf(item, allowFallback: false));
        Assert.Equal(new DateTimeOffset(Sent), OutlookComSession.ReceivedOf(item, allowFallback: true));
    }

    [Fact]
    public void ReceivedOf_FallsBackToCreationTime_WhenThereIsNoSentOn()
    {
        var item = Report(null, ("CreationTime", Created));          // not even a PropertyAccessor

        Assert.Equal(new DateTimeOffset(Created), OutlookComSession.ReceivedOf(item, allowFallback: true));
    }

    [Fact]
    public void ReceivedOf_ReceivedTimeInYear4501_CountsAsNoDate()
    {
        var item = Report(_ => throw new COMException("not set", unchecked((int)0x8004010F)), ("ReceivedTime", NoDate), ("SentOn", Sent));

        Assert.Null(OutlookComSession.ReceivedOf(item, allowFallback: false));
        Assert.Equal(new DateTimeOffset(Sent), OutlookComSession.ReceivedOf(item, allowFallback: true));
    }

    [Fact]
    public void ReceivedOf_NormalMail_UsesReceivedTime()
    {
        var item = Report(null, ("ReceivedTime", Received), ("SentOn", Sent));

        Assert.Equal(new DateTimeOffset(Received), OutlookComSession.ReceivedOf(item, allowFallback: true));
    }

    [Fact]
    public void ReceivedOf_DoesNotHideAnOutlookThatIsGone()
    {
        var item = Report(_ => throw new COMException("gone", unchecked((int)0x800706BA)));

        Assert.Throws<COMException>(() => OutlookComSession.ReceivedOf(item, allowFallback: true));
    }
}
