using System.Net;
using System.Text;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Components.Calendar;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// #109 K4: Calendar settings › Display saves per user (user-settings store, no DB column) and tells the page.
[Collection("AvatarPhotos")]
public class CalendarSettingsDisplayTests
{
    private static BunitContext Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new Empty(), disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton<ConfirmService>();
        ctx.Services.AddSingleton<PeopleLinks>();
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    private sealed class Empty : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/settings") ? """{"notifyDelegateChanges":true,"notifyShareRequests":true,"sharingIntroSeen":true}""" : "[]",
                    Encoding.UTF8, "application/json"),
            });
    }

    [Fact]
    public async Task Display_section_saves_working_hours_and_time_format()
    {
        using var ctx = Context();
        var changed = 0;
        var cut = ctx.Render<CalendarSettingsSheet>(p => p.Add(x => x.Open, true).Add(x => x.DisplayChanged, () => changed++));
        cut.WaitForElement(".cs-sec[aria-label=Display]");

        cut.Find("input[aria-label='Working hours start']").Change("07:00:00");
        cut.WaitForAssertion(() => Assert.Equal(1, changed));
        cut.FindAll("[aria-label='Time format'] button").First(b => b.TextContent.Trim() == "12-hour").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, changed));

        // the input shows what was saved
        cut.WaitForAssertion(() => Assert.Equal("07:00", cut.Find("input[aria-label='Working hours start']").GetAttribute("value")));
        await Task.CompletedTask;
    }
}
