using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Bunit;
using IPop.Application.Tickets;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// "Confirm" on a resolved ticket in the Dashboard's Needs your attention, desktop and phone.
public class DashboardConfirmTicketTests
{
    private static readonly Guid Id = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private sealed class Api : HttpMessageHandler
    {
        public bool Waiting = true;
        public int Confirms;
        public readonly TaskCompletionSource<HttpResponseMessage> Answer = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == $"/api/tickets/{Id}/confirm") { Confirms++; return await Answer.Task; }
            if (path == "/api/tickets") return Json(new TicketListDto([], DateTime.UtcNow, false, false));
            if (path == "/api/dashboard") return Json(new
            {
                firstName = "Jane", isAdmin = false, onlineCount = 0,
                kpis = new { mailUnread = 0, mailInbox = 0, chatUnread = 0, chatRooms = 0, openTasks = 0, overdueTasks = 0, ackPending = 0, missedCalls = 0 },
                agenda = Array.Empty<object>(), myTasks = Array.Empty<object>(), projects = Array.Empty<object>(), chats = Array.Empty<object>(),
                news = Array.Empty<object>(), online = Array.Empty<object>(), status = Array.Empty<object>(), notes = Array.Empty<object>(), transfers = Array.Empty<object>(),
                attention = Waiting ? new object[] { new { kind = "ticket", title = "Printer", sub = "ICT marked it fixed", cta = "Confirm", url = $"/tickets/{Id}", refId = Id, actionUrl = "https://idesk.example/t/1" } } : [],
            });
            return new(HttpStatusCode.NotFound);
        }

        public static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body) };
    }

    private static (BunitContext, IRenderedComponent<IPop.Web.Pages.Dashboard>, Api) Open(bool phone)
    {
        var api = new Api();
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var js = ctx.JSInterop.JSRuntime;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, js);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, new DirectoryEmployeeDto("U1", "Jane Smith", null, null, null, null, null, null, "jane@example.test", null, null, "on"));
        ctx.Services.AddSingleton(auth); ctx.Services.AddSingleton(http); ctx.Services.AddSingleton(new CallState(auth, http, js));
        ctx.Services.AddSingleton<TicketApi>(); ctx.Services.AddSingleton<PageCache>(); ctx.Services.AddSingleton<BadgeState>();
        ctx.Services.AddSingleton<PeopleLinks>(); ctx.Services.AddSingleton<ToastService>(); ctx.Services.AddSingleton<OverlayStack>();
        ctx.Services.AddSingleton<PhotoViewerState>();
        var state = new PhoneState(js); state.OnPhoneChanged(phone); ctx.Services.AddSingleton(state);
        // The page only needs the layout to take its title.
        var layout = new MainLayout();
        typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(layout, true);
        var cut = ctx.Render<IPop.Web.Pages.Dashboard>(p => p.AddCascadingValue(layout));
        cut.WaitForAssertion(() => Assert.Equal("Confirm", Button(cut).TextContent.Trim()));
        return (ctx, cut, api);
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<IPop.Web.Pages.Dashboard> cut) => cut.Find("button[aria-label='Confirm: Printer']");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Confirm_removes_the_row_and_a_double_click_asks_once(bool phone)
    {
        var (ctx, cut, api) = Open(phone); using var _ = ctx;

        Button(cut).Click();
        Button(cut).Click();
        api.Waiting = false;
        api.Answer.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = Id, status = TicketStatus.Closed }) });

        cut.WaitForAssertion(() => Assert.DoesNotContain("Printer", cut.Markup));
        Assert.Equal(1, api.Confirms);
        Assert.Contains(ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message == TicketConfirmText.Done);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Conflict, "still_running", "Open in iDesk: Printer", "https://idesk.example/t/1")]
    [InlineData(true, HttpStatusCode.Conflict, "still_running", "Open in iDesk: Printer", "https://idesk.example/t/1")]
    [InlineData(false, HttpStatusCode.Forbidden, "not_requester", "Open: Printer", "/tickets/33333333-3333-3333-3333-333333333333")]
    [InlineData(true, HttpStatusCode.Forbidden, "not_requester", "Open: Printer", "/tickets/33333333-3333-3333-3333-333333333333")]
    public void A_ticket_that_cannot_be_confirmed_here_offers_to_open_it(bool phone, HttpStatusCode status, string code, string label, string href)
    {
        var (ctx, cut, api) = Open(phone); using var _ = ctx;

        Button(cut).Click();
        api.Answer.SetResult(Api.Json(new { code, message = "x" }, status));

        cut.WaitForAssertion(() => Assert.Equal(href, cut.Find($"a[aria-label='{label}']").GetAttribute("href")));
        Assert.Empty(cut.FindAll("button[aria-label='Confirm: Printer']"));
    }

    [Fact]
    public void With_iDesk_down_the_button_stays()
    {
        var (ctx, cut, api) = Open(false); using var _ = ctx;

        Button(cut).Click();
        api.Answer.SetResult(Api.Json(new { code = "unreachable", message = "x" }, HttpStatusCode.ServiceUnavailable));

        cut.WaitForAssertion(() => Assert.Contains(ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message.StartsWith("Can't reach iDesk")));
        Assert.NotNull(Button(cut));
    }
}
