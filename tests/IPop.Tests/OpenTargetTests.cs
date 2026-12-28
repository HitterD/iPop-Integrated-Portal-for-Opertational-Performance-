using System.Text.Json;
using IPop.Application.Notifications;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// The C# twin of ipopOpenTarget runs the same cases as tests/open-handoff.test.cjs.
public class OpenTargetTests
{
    private sealed record Cases(string[] Inside, string[] Outside);

    private static Cases Load()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "tests", "open-target-cases.json"))) dir = dir.Parent;
        return JsonSerializer.Deserialize<Cases>(File.ReadAllText(Path.Combine(dir.FullName, "tests", "open-target-cases.json")), JsonSerializerOptions.Web)!;
    }

    [Fact]
    public void Same_answers_as_the_browser()
    {
        var cases = Load();
        Assert.All(cases.Inside, to => Assert.Equal(to, OpenTarget.PathOrNull(to)));
        Assert.All(cases.Outside, to => { Assert.Null(OpenTarget.PathOrNull(to)); Assert.Equal("/dashboard", OpenTarget.Safe(to)); });
    }

    [Fact]
    public void A_stored_notification_that_leads_outside_opens_the_dashboard() =>
        Assert.Equal("/dashboard", NotificationState.GetRedirectUrl(new ShellNotificationItem(
            Guid.NewGuid(), "system", "Payslip", "Open", null, DateTime.UtcNow, false, TargetUrl: "https://evil.test/slip")));
}
