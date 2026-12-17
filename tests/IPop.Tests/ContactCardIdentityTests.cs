using System.Reflection;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The contact card (Chat's profile drawer and DM info card, the Directory) acts on the person by KEY: the user id when the card knows it, the NIK
/// only for a card built without one. An ordinary user's card has an EMPTY NIK (office rule), so Invite to meeting, Message, Mail, Call and Calendar
/// must all still reach the person. Regression of PR #120 review finding 1: "Invite to meeting" opened with nobody invited.
public class ContactCardIdentityTests
{
    private static readonly Guid Ann = Guid.Parse("5a3b2527-c70e-41a0-b0f9-9c904eb1889b");

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = r });
    }

    private static (BunitContext Ctx, CallState Calls, PeopleLinks Links) Context()
    {
        var ctx = new BunitContext(); ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        HttpClient Http() => new(new NotFound()) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(Http(), ctx.JSInterop.JSRuntime);
        var calls = new CallState(auth, Http(), ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth); ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new FavoriteContacts(ctx.JSInterop.JSRuntime, auth));
        ctx.Services.AddScoped<PeopleLinks>(); ctx.Services.AddScoped<CalendarLinks>();
        ctx.Services.AddScoped<PhotoViewerState>();
        return (ctx, calls, ctx.Services.GetRequiredService<PeopleLinks>());
    }

    private static Employee Person(string nik, Guid? id) => new("Ann Lee", "—", nik, "—", "—", "ICT", "ICT", "HQ", null, "—", "ann@x.test", "on", "#0a84ff", UserId: id);
    private static string Token(string href, string param) => System.Web.HttpUtility.ParseQueryString(new Uri("http://x" + href).Query)[param]!;

    [Theory]
    [InlineData("")]                // an ordinary user's card: the server sent no NIK
    [InlineData("19-0110")]         // an admin's card: the NIK is there, the id still wins
    public void Invite_to_meeting_Calendar_Message_Mail_and_Call_reach_the_person_by_user_id(string nik)
    {
        var (ctx, calls, links) = Context(); using var _ = ctx;
        string? called = null;
        calls.PracticeCall = key => { called = key; return true; };
        var nav = ctx.Services.GetRequiredService<NavigationManager>();
        var cut = ctx.Render<ContactCard>(p => p.Add(c => c.Person, Person(nik, Ann)));

        var invite = cut.Find(".hero-invite a").GetAttribute("href")!;
        Assert.StartsWith("/calendar?new=1", invite);
        Assert.Equal(Ann.ToString("D"), links.Nik(Token(invite, "people")));            // the attendee is there, and it is the id
        Assert.DoesNotContain("19-0110", invite);
        Assert.Equal(Ann.ToString("D"), links.Nik(cut.Find("a.hero-btn").GetAttribute("href")!.Split('/').Last()));

        cut.Find(".hero-btn[aria-label='Mail']").Click();
        Assert.Equal(Ann.ToString("D"), links.Nik(Token(new Uri(nav.Uri).PathAndQuery, "to")));
        cut.Find(".hero-btn[aria-label='Message']").Click();
        Assert.Equal(Ann.ToString("D"), links.Nik(Token(new Uri(nav.Uri).PathAndQuery, "p")));
        cut.Find(".hero-btn[aria-label='Call']").Click();
        cut.WaitForAssertion(() => Assert.Equal(Ann.ToString("D"), called));
    }

    [Fact]
    public void A_card_built_without_a_user_id_still_falls_back_to_its_NIK()
    {
        var (ctx, calls, links) = Context(); using var _ = ctx;
        string? called = null;
        calls.PracticeCall = key => { called = key; return true; };
        var cut = ctx.Render<ContactCard>(p => p.Add(c => c.Person, Person("E123", null)));
        Assert.Equal("E123", links.Nik(Token(cut.Find(".hero-invite a").GetAttribute("href")!, "people")));
        cut.Find(".hero-btn[aria-label='Call']").Click();
        cut.WaitForAssertion(() => Assert.Equal("E123", called));
    }

    [Fact]
    public void Chat_builds_the_card_person_with_the_user_id_even_when_the_server_sends_no_NIK()
    {
        var map = typeof(IPop.Web.Pages.Chat).GetMethod("MapEmployee", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dto = new DirectoryEmployeeDto("", "Ann Lee", null, null, null, null, null, null, "ann@x.test", null, null, "on", UserId: Ann);
        var person = (Employee)map.Invoke(null, [dto, Ann])!;
        Assert.Equal(Ann, person.UserId);
        Assert.Equal(Ann.ToString("D"), person.Key);
        // Even if the server forgot the id in the body, the id the card was opened with is used.
        var noId = (Employee)map.Invoke(null, [dto with { UserId = null }, Ann])!;
        Assert.Equal(Ann, noId.UserId);
    }
}
