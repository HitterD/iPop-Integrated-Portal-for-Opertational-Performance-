using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Tickets;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The Confirm button on the ticket page, desktop and phone.
public class TicketConfirmUiTests
{
    private static readonly Guid Id = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime T0 = new(2026, 10, 3, 1, 0, 0, DateTimeKind.Utc);

    private sealed class Api : HttpMessageHandler
    {
        public string Status = TicketStatus.Resolved;
        public HttpStatusCode Answer = HttpStatusCode.OK;
        public string Code = "";
        public List<string?> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/confirm"))
            {
                Bodies.Add(req.Content is null ? null : await req.Content.ReadAsStringAsync(ct));
                if (Answer != HttpStatusCode.OK) return new(Answer) { Content = JsonContent.Create(new { code = Code, message = "from the server" }) };
                Status = TicketStatus.Closed;
                return Json(Ticket());
            }
            if (path.EndsWith("/messages")) return Json(new TicketMessagesDto([], 0, null, false, null));
            if (path.EndsWith(Id.ToString())) return Json(Ticket());
            return Json(new TicketListDto([new(Id, "N1", null, "IPOP", Status, "LOW", "it", "IT", "NETWORK", "Wifi mati", T0, T0)], T0, false, false));
        }

        private TicketDetailDto Ticket() => new(Id, "N1", null, "IPOP", Status, "LOW", "it", "IT", "NETWORK", "Wifi mati", null, null, null, null,
            null, null, null, null, null, T0, T0, T0, null, "https://idesk.example/t/1", null, [], []);
        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    private static (BunitContext, IRenderedComponent<IPop.Web.Pages.Tickets>, Api) Open(bool phone, HttpStatusCode answer = HttpStatusCode.OK, string code = "")
    {
        var api = new Api { Answer = answer, Code = code };
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, new DirectoryEmployeeDto("U1", "Jane Smith", null, null, null, null, null, null, "jane@example.test", null, null, "on"));
        ctx.Services.AddSingleton(auth); ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton<TicketApi>(); ctx.Services.AddSingleton<PageCache>();
        ctx.Services.AddSingleton<BadgeState>(); ctx.Services.AddSingleton<PeopleLinks>(); ctx.Services.AddSingleton<CalendarLinks>();
        var toasts = new ToastService();
        ctx.Services.AddSingleton(toasts); ctx.Services.AddSingleton<ConfirmService>(); ctx.Services.AddSingleton<OverlayStack>();
        ctx.Services.AddSingleton(new NotificationState(auth, http, toasts, ctx.JSInterop.JSRuntime));
        var state = new PhoneState(ctx.JSInterop.JSRuntime); state.OnPhoneChanged(phone); ctx.Services.AddSingleton(state);
        var cut = ctx.Render<IPop.Web.Pages.Tickets>(p => p.Add(x => x.Id, Id));
        cut.WaitForAssertion(() => Assert.Equal("Confirm", cut.Find("button.tk2-conf").TextContent.Trim()));
        return (ctx, cut, api);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Confirm_closes_the_ticket_on_the_page_and_sends_nobodys_NIK(bool phone)
    {
        var (ctx, cut, api) = Open(phone); using var _ = ctx;

        cut.Find("button.tk2-conf").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".tk2-confirm")));
        Assert.Equal([null], api.Bodies);
        Assert.Equal(0, ctx.Services.GetRequiredService<BadgeState>()[TicketEvents.BadgeKey]);
        Assert.Contains(ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message == TicketConfirmText.Done);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "still_running", "still running", false, "Open in iDesk")]
    [InlineData(HttpStatusCode.Forbidden, "not_requester", "Only the person who reported", false, null)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unreachable", "Can't reach iDesk", true, "Confirm")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "not_registered", "isn't active", true, "Confirm")]
    public void A_refusal_is_explained_in_the_card(HttpStatusCode status, string code, string says, bool again, string? button)
    {
        var (ctx, cut, _) = Open(false, status, code); using var __ = ctx;

        cut.Find("button.tk2-conf").Click();

        cut.WaitForAssertion(() => Assert.Contains(says, cut.Find(".tk2-cerr[role=alert]").TextContent));
        Assert.Equal(again ? 1 : 0, cut.FindAll("button.tk2-conf").Count);
        Assert.Equal(button, cut.FindAll(".tk2-conf").SingleOrDefault()?.TextContent.Trim());
        if (status == HttpStatusCode.Conflict) Assert.Equal("https://idesk.example/t/1", cut.Find("a.tk2-conf").GetAttribute("href"));
    }

    [Fact]
    public void A_ticket_that_moved_on_shows_its_real_status()
    {
        var (ctx, cut, api) = Open(false, HttpStatusCode.BadRequest, "not_resolved"); using var _ = ctx;
        api.Status = TicketStatus.InProgress;

        cut.Find("button.tk2-conf").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".tk2-confirm")));
        Assert.Contains(ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message == "from the server");
    }
}
