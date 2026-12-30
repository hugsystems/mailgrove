using Mailgrove.Contracts;

namespace Mailgrove.Index.Tests;

/// <summary>The date operators of the search box: whole days, months and years, both ends included, and nothing that is silently ignored.</summary>
public class DateOperatorTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static DateTimeOffset Local(int y, int m, int d, int h = 0, int min = 0, int s = 0) => new(new DateTime(y, m, d, h, min, s, DateTimeKind.Local));

    private static async Task<long> CountAsync(string text, params DateTimeOffset[] dates)
    {
        using var d = new TempDir();
        using var ix = new SqliteSearchIndex(d.File("i.db"));
        await ix.AddAsync(dates.Select((x, i) => TestMail.Doc("mail " + i, date: x)).ToList(), Ct);
        return (await ix.SearchAsync(new SearchQuery { Text = text }, Ct)).TotalCount;
    }

    [Fact]
    public async Task Before_includes_the_whole_day_and_nothing_of_the_next_one()
    {
        Assert.Equal(0, await CountAsync("before:2024-03-31", Local(2024, 4, 1)));
        Assert.Equal(2, await CountAsync("before:2024-03-31", Local(2024, 3, 31), Local(2024, 3, 31, 23, 59, 59), Local(2024, 4, 1)));
        Assert.Equal(1, await CountAsync("after:2024-04-01", Local(2024, 3, 31, 23, 59, 59), Local(2024, 4, 1)));
    }

    [Theory]
    [InlineData("before:9999-12-31", 1)]
    [InlineData("after:0001-01-01", 1)]
    [InlineData("before:0001-01-01", 0)]
    [InlineData("after:9999-12-31", 0)]
    [InlineData("before:9999", 1)]
    [InlineData("before:9999-12", 1)]
    [InlineData("after:0001", 1)]
    public async Task The_first_and_the_last_possible_day_do_not_throw(string text, int expected) =>
        Assert.Equal(expected, await CountAsync(text, Local(2024, 5, 5)));

    [Theory]
    [InlineData("after:2024", 3)]
    [InlineData("before:2024", 3)]
    [InlineData("after:2024 before:2024", 2)]
    [InlineData("after:2024-02", 2)]
    [InlineData("before:2024-02", 3)]
    [InlineData("after:2024-02 before:2024-02", 1)]
    public async Task A_year_or_a_month_is_a_time_range(string text, int expected) =>
        Assert.Equal(expected, await CountAsync(text, Local(2023, 12, 31, 23, 59, 59), Local(2024, 1, 1), Local(2024, 2, 29, 23, 0, 0), Local(2025, 1, 1)));

    [Theory]
    [InlineData("after:yesterday")]
    [InlineData("before:31.12.2024")]
    [InlineData("after:2024-13")]
    [InlineData("before:2024-02-30")]
    [InlineData("mail after:24")]
    public async Task What_is_no_date_does_not_show_all_mails(string text) => Assert.Equal(0, await CountAsync(text, Local(2024, 5, 5)));

    [Theory]
    [InlineData("mail after:")]
    [InlineData("mail before: ")]
    public async Task An_operator_that_is_still_being_typed_changes_nothing(string text) => Assert.Equal(1, await CountAsync(text, Local(2024, 5, 5)));

    [Theory]
    [InlineData("from:\" OR 1=1 --")]
    [InlineData("folder:%_'\\")]
    [InlineData("subject:NEAR( * ^ -\"")]
    [InlineData("body: attachment:")]
    public async Task Odd_input_does_not_throw(string text) => await CountAsync(text, Local(2024, 5, 5));
}
