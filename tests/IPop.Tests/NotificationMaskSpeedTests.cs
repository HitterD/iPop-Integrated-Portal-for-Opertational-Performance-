using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using IPop.Application.Notifications;
using IPop.Web.Pages;
using Xunit;

namespace IPop.Tests;

/// The mask runs in the browser for every row of a list, and on the server for pushes, the Notifier and the Dashboard.
public class NotificationMaskSpeedTests
{
    /// A source-generated regex this large stalls the page for seconds while the WebAssembly runtime optimises it
    /// (the list of notifications took 12 s to appear). The browser needs them built at run time.
    [Theory]
    [InlineData(typeof(PasscodeMask))]
    [InlineData(typeof(MeetingLinkMask))]
    public void The_patterns_are_built_at_run_time_not_source_generated(Type mask)
    {
        var patterns = mask.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.ReturnType == typeof(Regex) && m.GetParameters().Length == 0).ToList();
        Assert.NotEmpty(patterns);
        Assert.All(patterns, m => Assert.True(m.Invoke(null, null)!.GetType() == typeof(Regex), m.Name));
    }

    /// Long and hostile text: each must stay in proportion to its length (a pattern that backtracks would run for minutes).
    public static TheoryData<string, string> BadText() => new()
    {
        { "names with nothing after", string.Concat(Enumerable.Repeat("pass ", 20_000)) },
        { "a chain of mentions", "password " + string.Concat(Enumerable.Repeat("@ab cd ", 14_000)) },
        { "letters without end", "password: " + new string('a', 100_000) },
        { "name after name", string.Concat(Enumerable.Repeat("passcode rapat zoom teams wifi room baru ", 2_400)) },
        { "digits without end", "otp " + string.Concat(Enumerable.Repeat("12 ", 30_000)) },
        { "a long address", "https://zoom.example/j/1?" + string.Concat(Enumerable.Repeat("pwd&", 25_000)) },
        { "markup", string.Concat(Enumerable.Repeat("<td>Password</td><td><b>", 4_000)) },
    };

    [Theory]
    [MemberData(nameof(BadText))]
    public void Long_and_hostile_text_is_masked_in_proportion_to_its_length(string what, string text)
    {
        var watch = Stopwatch.StartNew();
        PasscodeMask.Body(text);
        PasscodeMask.Title(text);
        PasscodeMask.Html(text);
        Assert.True(watch.Elapsed < LoadTest.Limit, $"{what}: {watch.Elapsed}");
    }

    [Fact]
    public void A_row_is_worked_out_once_however_often_the_page_renders()
    {
        static Notifications.NotificationItemDto Row(string body) => Notifications.ToItem(new("chat:1", "chat", DateTime.UtcNow, 1, 1, false, [], null, false, null,
            new(Guid.NewGuid(), "chat", "Yoga", body, DateTime.UtcNow, false, "/chat/1", null, "Yoga", "chat.message", "dm")));
        var row = Row("Meeting passcode: 482913");
        var first = Notifications.RowShown(row);
        Assert.DoesNotContain("482913", first.Text);
        Assert.Same(first, Notifications.RowShown(row));
        Assert.Equal("Meeting at ten", Notifications.RowShown(Row("Meeting at ten")).Text);
    }
}
