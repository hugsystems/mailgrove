using System.Globalization;
using Mailgrove.Contracts;
using Mailgrove.Localization;
using Mailgrove.Sources.Outlook;
using Microsoft.Win32;
using Xunit;

namespace Mailgrove.Sources.Tests;

[CollectionDefinition("culture of the process", DisableParallelization = true)]
public sealed class CultureCollection;

/// <summary>
/// Outlook reads a date in a filter by the region of Windows. The language of Mailgrove is something else: "12/1/2026" is 1 December for one and 12 January for the other, and emails are missing
/// without an error.
/// </summary>
[Collection("culture of the process")]
public sealed class OutlookDateFilterTests : IDisposable
{
    private readonly (CultureInfo Loc, CultureInfo Current, CultureInfo Ui, CultureInfo? Default, CultureInfo? DefaultUi) _before =
        (Loc.Culture, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture, CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);

    public void Dispose()
    {
        (Loc.Culture, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_before.Loc, _before.Current, _before.Ui);
        (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture) = (_before.Default, _before.DefaultUi);
    }

    private static DateTimeOffset Local(int year, int month, int day, int hour = 0, int minute = 0) => new(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local));

    public static TheoryData<string, string, int> Cases()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var (language, region) in new[] { ("en", "de-DE"), ("de", "en-US"), ("en", "en-US"), ("de", "de-DE") })
            foreach (var day in new[] { 1, 12, 13, 25 }) data.Add(language, region, day);
        return data;
    }

    /// <summary>Everything before the limit is found, and nothing else.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_limit_is_the_day_that_was_meant(string language, string region, int day)
    {
        Loc.Apply(language);
        using var outlook = new FakeOutlook { Region = region };
        var limit = Local(2026, 12, day);
        foreach (var (id, date) in new[] { ("long ago", Local(2020, 5, 5)), ("in January", Local(2026, 1, 11)), ("in between", Local(2026, 6, 15)), ("just before", limit.AddMinutes(-1)), ("at the limit", limit), ("later", limit.AddDays(3)) })
            outlook.Add("F", id, date);
        using var source = Source(outlook, region);
        var found = new List<string>();
        await foreach (var m in source.EnumerateAsync(null, new SourceFilter { OlderThan = limit }, default)) found.Add(m.Envelope.SourceItemId);
        Assert.Equal(["long ago", "in January", "in between", "just before"], found);
    }

    /// <summary>The run before has archived everything up to the mark. With month and day swapped, the next emails are not found, and later the mark goes past them for good.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task New_mail_behind_the_mark_is_found(string language, string region, int day)
    {
        Loc.Apply(language);
        using var outlook = new FakeOutlook { Region = region };
        outlook.Add("F", "old", Local(2026, 1, day, 8));
        var cursor = await ReadAsync(outlook, region, null, "old");
        outlook.Add("F", "new", Local(2026, 1, day, 9));
        outlook.Add("F", "newer", Local(2026, 2, 3));
        cursor = await ReadAsync(outlook, region, cursor, "new", "newer");
        outlook.Add("F", "next year", Local(2027, 3, 4));
        await ReadAsync(outlook, region, cursor, "next year");
    }

    private static async Task<SourceCursor> ReadAsync(FakeOutlook outlook, string region, SourceCursor? cursor, params string[] expected)
    {
        using var source = Source(outlook, region);
        var found = new List<string>();
        await foreach (var m in source.EnumerateAsync(cursor, new SourceFilter(), default)) found.Add(m.Envelope.SourceItemId);
        Assert.Equal(expected, found);
        return source.CurrentCursor;
    }

    private static OutlookComMailSource Source(FakeOutlook outlook, string region) => Source(outlook, WindowsDateFormat.Of(region));
    private static OutlookComMailSource Source(FakeOutlook outlook, WindowsDateFormat dates) => new(new AccountSettings { Id = "ol", DisplayName = "x", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\mail\archive.pst" },
        () => new OutlookComSession(outlook.Namespace, dates: dates), Path.Combine(Path.GetTempPath(), "mailgrove-test-dates"));

    /// <summary>Windows cannot read back what it writes in this format, or does not write it at all. Then Outlook gives everything, and the limit and the mark are applied here.</summary>
    [Theory]
    [MemberData(nameof(UnusableFormats))]
    public async Task Without_a_usable_format_nothing_is_missed_and_nothing_too_young_is_read(string region, string date, string time)
    {
        var dates = new WindowsDateFormat(region, date, time);
        using var outlook = new FakeOutlook { Region = region };
        var limit = Local(2026, 12, 1);
        foreach (var (id, day) in new[] { ("long ago", Local(1999, 5, 5)), ("just before", limit.AddMinutes(-1)), ("at the limit", limit), ("later", limit.AddDays(3)) }) outlook.Add("F", id, day);
        async Task<(List<string> Found, SourceCursor Cursor)> Read(SourceCursor? cursor, DateTimeOffset? olderThan)
        {
            using var source = Source(outlook, dates);
            var found = new List<string>();
            await foreach (var m in source.EnumerateAsync(cursor, new SourceFilter { OlderThan = olderThan }, default)) found.Add(m.Envelope.SourceItemId);
            return (found, source.CurrentCursor);
        }
        var first = await Read(null, limit);
        Assert.Equal(["long ago", "just before"], first.Found);
        var second = await Read(first.Cursor, null);
        Assert.Equal(["at the limit", "later"], second.Found);
        outlook.Add("F", "new", limit.AddDays(4));
        Assert.Equal(["new"], (await Read(second.Cursor, null)).Found);
    }

    public static TheoryData<string, string, string> UnusableFormats => new()
    {
        { "th-TH", "yyyy-dd-MM", "HH:mm" }, { "th-TH", "d.M.yy", "HH:mm" }, { "de-DE", new string('.', 300) + "dd.MM.yyyy", "HH:mm" }, { "de-DE", "MM.yyyy.dd", "mm:HH" }, { "en-US", "dd/MM/yyyy", "h:mm tt" }, { "de-DE", "", "" },
    };

    /// <summary>
    /// An item could not be read, and the mark went past it: only the list of the source still knows it. Then the user raises the age limit, and it is too young for many runs. It can be read all that time, so
    /// it is neither reported nor taken off the list, whether Outlook leaves it out or Mailgrove does, and it is read when it is old enough.
    /// </summary>
    [Theory]
    [InlineData("dd.MM.yyyy", true)]
    [InlineData("dd.MM.yyyy", false)]
    [InlineData("MM.yyyy.dd", true)]                                           // cannot be used: Outlook gives everything
    [InlineData("MM.yyyy.dd", false)]
    public async Task An_item_of_the_list_that_is_too_young_now_stays_on_it(string format, bool hasDate)
    {
        using var outlook = new FakeOutlook { Region = "de-DE" };
        var day = Local(2026, 5, 1, 9);
        var item = outlook.Add("F", "unreadable once", hasDate ? day : null);
        item.SentOn = day.DateTime;
        outlook.Add("F", "next", day.AddMinutes(30));
        SourceCursor? cursor = null;
        async Task<(List<string> Found, IReadOnlyList<string> Notes)> Read(DateTimeOffset? olderThan)
        {
            using var source = Source(outlook, new WindowsDateFormat("de-DE", format, "HH:mm"));
            var found = new List<string>();
            await foreach (var m in source.EnumerateAsync(cursor, new SourceFilter { OlderThan = olderThan }, default)) found.Add(m.Envelope.SourceItemId);
            cursor = source.CurrentCursor;
            return (found, source.Notes);
        }
        item.Fail["*"] = FakeOutlook.Failed;
        Assert.Equal(["next"], (await Read(day.AddHours(1))).Found);

        item.Fail.Clear();
        for (var run = 0; run < OutlookComMailSource.MaxRetryAttempts + 2; run++)
        {
            var (found, notes) = await Read(day.AddHours(-1));
            Assert.Empty(found);
            Assert.Empty(notes);
        }
        Assert.Equal(["unreadable once"], (await Read(day.AddHours(1))).Found);
        Assert.Empty((await Read(null)).Found);
    }

    /// <summary>The same in the delete pass: only what is old enough would be deleted, and the run of the account is not ended.</summary>
    [Theory]
    [InlineData("d.M.yy")]
    [InlineData("yyyy-dd-MM")]
    public async Task Without_a_usable_format_no_young_email_is_deleted(string date)
    {
        using var a = new OutlookArchive { Dates = new WindowsDateFormat("th-TH", date, "HH:mm"), DeleteFromSource = true };
        a.Outlook.Region = "th-TH";
        a.Outlook.Add("F", "old", DateTimeOffset.Now.AddDays(-40));
        a.Outlook.Add("F", "young", DateTimeOffset.Now.AddHours(-2));
        var r = await a.RunAsync();
        Assert.False(r.Accounts.Single().Aborted);
        Assert.Equal((1, 1, 1), (a.Copies("old"), a.Copies("young"), r.WouldDelete));
    }

    /// <summary>Without a region given, it is the one of Windows, whatever language Mailgrove has, and also on a thread that is started later. Read only; nothing is changed on this PC.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void The_format_comes_from_the_region_settings_of_the_user(string language)
    {
        Loc.Apply(language);
        using var settings = Registry.CurrentUser.OpenSubKey(@"Control Panel\International")!;
        string? literal = null;
        WindowsDateFormat? used = null;
        var later = new Thread(() => { used = WindowsDateFormat.OfUser(); literal = OutlookRestrictFilter.Build(null, Local(2026, 12, 1)); });
        later.Start();
        later.Join();
        Assert.Equal((settings.GetValue("sShortDate"), settings.GetValue("sShortTime")), (used!.ShortDate, used.ShortTime));
        Assert.Equal($"[ReceivedTime] < '{used.Write(new DateTime(2026, 12, 1))}'", literal);
    }

    [Theory]
    [InlineData("en-US", "yyyy-MM-dd", "HH:mm", "2026-12-01 14:07")]
    [InlineData("de-DE", "d.M.yy", "H:mm", "1.12.2026 14:07")]                 // two digits of a year could be any century
    [InlineData("en-US", "dd MMM yyyy", "h:mm tt", "01 Dec 2026 2:07 PM")]
    [InlineData("en-US", "dd/MM/yyyy", "h:mm tt", null)]                       // Windows here reads it the American way, also in digits: not used at all
    public void A_format_that_the_user_has_changed_is_used(string region, string date, string time, string? expected) =>
        Assert.Equal(expected, new WindowsDateFormat(region, date, time).Write(new DateTime(2026, 12, 1, 14, 7, 0)));

    /// <summary>What the region writes is not always read by Windows itself: the dot behind the year in Serbian, the Persian calendar.</summary>
    [Theory]
    [InlineData("sr-Latn-RS", "01/12/2026 14:07")]
    [InlineData("fa-IR", "01/12/2026 14:07")]
    [InlineData("ja-JP", "2026/12/01 14:07")]
    public void A_format_that_windows_cannot_read_is_replaced_by_digits_in_the_order_of_the_region(string region, string expected) =>
        Assert.Equal(expected, WindowsDateFormat.Of(region).Write(new DateTime(2026, 12, 1, 14, 7, 0)));

    [Fact]
    public void A_date_before_the_calendar_of_windows_is_its_first_day() => Assert.Equal("01.01.1601 00:00", WindowsDateFormat.Of("de-DE").Write(new DateTime(1600, 12, 31, 19, 0, 0)));
}
