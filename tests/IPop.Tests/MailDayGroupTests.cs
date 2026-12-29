using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

public class MailDayGroupTests
{
    [Theory]
    [InlineData("2026-12-29T23:59", "Today")]
    [InlineData("2026-12-28T00:00", "Yesterday")]
    [InlineData("2026-12-23T10:00", "This week")]
    [InlineData("2026-12-22T10:00", "Earlier in December")]
    [InlineData("2026-12-01T10:00", "Earlier in December")]
    [InlineData("2026-11-30T10:00", "November")]
    [InlineData("2025-12-29T10:00", "December 2025")]
    // scheduled: ahead of today
    [InlineData("2026-12-30T09:00", "Tomorrow")]
    [InlineData("2026-12-31T09:00", "December")]
    [InlineData("2027-01-05T09:00", "January 2027")]
    public void Headings_go_by_day_then_by_month(string at, string expected)
        => Assert.Equal(expected, MailDayGroup.Of(DateTime.Parse(at), new DateTime(2026, 12, 29, 13, 0, 0)));

    [Fact]
    public void Last_week_across_a_month_end_is_still_this_week_and_no_date_is_earlier()
    {
        Assert.Equal("This week", MailDayGroup.Of(new DateTime(2026, 11, 28), new DateTime(2026, 12, 2)));
        Assert.Equal("Earlier", MailDayGroup.Of(null, DateTime.Today));
    }
}
