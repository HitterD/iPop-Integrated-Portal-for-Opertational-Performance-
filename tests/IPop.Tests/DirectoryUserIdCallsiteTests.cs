using System.Net;
using System.Text.Json;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Components.Phone.Directory;
using IPop.Web.Models;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 230 step B, Directory call-sites: avatars, photo viewer, favorites, profile links and presence use the
/// user id; Chat's ContactCard callers that build an Employee without one keep working on the NIK.
[Collection("AvatarPhotos")]
public class DirectoryUserIdCallsiteTests : IDisposable
{
    private static readonly Guid Jane = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Boss = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly Uri Api = new("https://api.test");

    public DirectoryUserIdCallsiteTests() => AvatarPhotos.Clear();
    public void Dispose() { AvatarPhotos.LegacyLoader = null; AvatarPhotos.Clear(); }

    /// The pre-item-230 positional constructor still compiles: UserId/ManagerId default to null.
    private static Employee Legacy() => new("JANE SMITH", "SECRET POSITION", "SECRET-NIK", "1204", "Office", "ICT", "ict",
        "Sepanjang", "sja", "Mary", "jane@example.invalid", "on", "#123528");

    private static Employee WithId() => Legacy() with { UserId = Jane, ManagerId = Boss, ManagerNik = "BOSS-NIK" };

    private sealed class Server : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            var body = request.Method == HttpMethod.Get ? "[]" : JsonSerializer.Serialize(new { favorite = request.Method == HttpMethod.Put });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static (BunitContext ctx, Server server) Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var server = new Server();
        var http = new HttpClient(server) { BaseAddress = Api };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
            new DirectoryEmployeeDto("ME-NIK", "Me", null, null, null, null, null, null, "", null, null, "on", UserId: Guid.NewGuid()));
        var links = new PeopleLinks();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(links);
        ctx.Services.AddSingleton(new CalendarLinks(links));
        ctx.Services.AddSingleton(new FavoriteContacts(ctx.JSInterop.JSRuntime, auth));
        ctx.Services.AddSingleton(new CallState(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<PhotoViewerState>();
        return (ctx, server);
    }

    [Fact]
    public void Employee_key_is_the_user_id_and_falls_back_to_the_nik_for_old_callers()
    {
        Assert.Equal("SECRET-NIK", Legacy().Key);
        Assert.Null(Legacy().UserId);
        Assert.Equal(Jane.ToString("D"), WithId().Key);
        Assert.Equal("On leave", (Legacy() with { Status = "leave" }).StatusLabel);
    }

    [Fact]
    public void Directory_map_carries_user_and_manager_ids_and_seeds_the_colour_from_the_user_id()
    {
        var dto = new DirectoryEmployeeDto("N1", "Jane", null, "ICT", "ict", "Sepanjang", "sja", "Mary", "j@x", null, null, "leave",
            ManagerNik: "BOSS-NIK", UserId: Jane, ManagerId: Boss, BackOn: "2026-12-21");
        var e = IPop.Web.Pages.Directory.Map(dto);
        Assert.Equal(Jane, e.UserId);
        Assert.Equal(Boss, e.ManagerId);
        Assert.Equal(Jane.ToString("D"), e.Key);
        Assert.Equal(AvatarPalette.For(Jane.ToString("D")), e.Color);
        Assert.Equal("On leave", e.StatusLabel);
    }

    [Fact]
    public void Phone_rows_and_detail_show_the_photo_by_user_id_and_select_by_key()
    {
        AvatarPhotos.Set(Api, new Dictionary<string, string> { [Jane.ToString("D")] = "ph-jane" });
        var (ctx, _) = Context();
        using var _ctx = ctx;
        Employee? chosen = null;
        var rows = ctx.Render<PeoplePhone>(p => p.Add(x => x.People, new[] { WithId() }).Add(x => x.Selecting, true)
            .Add(x => x.Selected, new HashSet<string> { Jane.ToString("D") }).Add(x => x.OnSelect, v => chosen = v));
        Assert.Contains("/api/photos/ph-jane", rows.Markup);
        Assert.DoesNotContain("SECRET-NIK", rows.Markup);
        Assert.Equal("true", rows.Find("button[role=checkbox]").GetAttribute("aria-checked"));
        rows.Find("button[role=checkbox]").Click();
        Assert.Equal(Jane, chosen?.UserId);

        var detail = ctx.Render<PersonPhone>(p => p.Add(x => x.Person, WithId()));
        Assert.DoesNotContain("SECRET-NIK", detail.Markup);
        detail.Find("button.pav-view").Click();
        var viewer = ctx.Services.GetRequiredService<PhotoViewerState>();
        Assert.Equal($"{Api.ToString().TrimEnd('/')}/api/photos/ph-jane/large", viewer.Url);
        Assert.False(AvatarPhotos.LegacyWanted);      // nothing asked for the NIK-keyed photo map
    }

    [Fact]
    public async Task Contact_card_uses_the_user_id_for_avatar_manager_and_favorite()
    {
        AvatarPhotos.Set(Api, new Dictionary<string, string> { [Jane.ToString("D")] = "ph-jane", [Boss.ToString("D")] = "ph-boss" });
        var (ctx, server) = Context();
        using var _ctx = ctx;
        var card = ctx.Render<ContactCard>(p => p.Add(x => x.Person, WithId()));
        Assert.Contains("/api/photos/ph-jane", card.Markup);
        Assert.Contains("/api/photos/ph-boss", card.Markup);
        Assert.DoesNotContain("SECRET-NIK", card.Markup);
        // #99: the calendar person page accepts a user id, so the card's Calendar link carries one.
        var calendar = card.Find("a.hero-btn[title='View calendar']").GetAttribute("href")!;
        Assert.Equal(Jane, ctx.Services.GetRequiredService<PeopleLinks>().UserId(calendar.Split('/').Last()));
        await card.InvokeAsync(() => card.Find("button.inset-action-row").Click());
        Assert.Contains($"PUT /api/directory/favorites/{Jane:D}", server.Requests);
        Assert.True(ctx.Services.GetRequiredService<FavoriteContacts>().IsFavorite(Jane));
        Assert.False(AvatarPhotos.LegacyWanted);
    }

    [Fact]
    public async Task Contact_card_still_works_for_chat_callers_that_only_have_a_nik()
    {
        var legacyLoads = 0;
        AvatarPhotos.LegacyLoader = () => { legacyLoads++; return Task.CompletedTask; };
        var (ctx, server) = Context();
        using var _ctx = ctx;
        var card = ctx.Render<ContactCard>(p => p.Add(x => x.Person, Legacy()));
        Assert.Equal(1, legacyLoads);                 // the avatar asked for the NIK map: compat path still live
        await card.InvokeAsync(() => card.Find("button.inset-action-row").Click());
        Assert.Contains("PUT /api/directory/favorites/SECRET-NIK", server.Requests);
    }

    [Theory]
    [InlineData("leave", "2026-12-21", "On leave · back Mon 21 Dec")]
    [InlineData("leave", null, "On leave")]
    [InlineData("on", null, "Online")]
    [InlineData("busy", null, "Busy")]
    [InlineData("away", null, "Away")]
    public void Profile_status_label_handles_on_leave(string status, string? backOn, string expected)
        => Assert.Equal(expected, EmployeeProfile.StatusLabel(status, null, backOn));

    [Fact]
    public void Profile_keeps_the_requested_key_when_chat_users_hides_the_nik_from_non_admins()
    {
        // #97: /api/chat/users/{key} sends Nik = "" to non-admins; the profile works with the user id it asked by.
        var reply = new DirectoryEmployeeDto("", "Jane", null, "ICT", "ict", null, null, null, "j@x", null, null, "leave", UserId: Jane, BackOn: "2026-12-21");
        var links = new PeopleLinks();
        var key = EmployeeProfile.LookupKey(links, links.Token(Jane))!;
        var d = reply.WithKey(key);
        Assert.Equal(Jane.ToString("D"), d.Nik);
        Assert.Equal(Jane, d.UserId);
        Assert.Equal("On leave · back Mon 21 Dec", EmployeeProfile.StatusLabel(d.Status, null, d.BackOn));
    }

    [Fact]
    public void Profile_route_accepts_user_id_tokens_and_old_nik_links()
    {
        var links = new PeopleLinks();
        Assert.Equal(Jane.ToString("D"), EmployeeProfile.LookupKey(links, links.Token(Jane)));
        Assert.Equal(Jane.ToString("D"), EmployeeProfile.LookupKey(links, Jane.ToString("N")));
        Assert.Equal("OLD-NIK", EmployeeProfile.LookupKey(links, links.Token("OLD-NIK")));
        Assert.Equal("OLD-NIK", EmployeeProfile.LookupKey(links, "OLD-NIK"));
        Assert.Null(EmployeeProfile.LookupKey(links, " "));
        var route = (RouteAttribute)Attribute.GetCustomAttribute(typeof(EmployeeProfile), typeof(RouteAttribute))!;
        Assert.Equal("/directory/person/{PersonKey}", route.Template);
    }

    private static string Web(params string[] parts) =>
        Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "IPop.Web", .. parts]);

    [Fact]
    public void Directory_pages_listen_to_presence_by_id_and_no_longer_pass_niks_to_avatars()
    {
        var profile = File.ReadAllText(Web("Pages", "EmployeeProfile.razor"));
        var people = File.ReadAllText(Web("Pages", "Directory.People.cs"));
        foreach (var src in new[] { profile, people })
        {
            Assert.Contains("Auth.PresenceChangedById += OnPresenceChanged", src);
            Assert.DoesNotContain("Auth.PresenceChanged +=", src);
        }
        foreach (var file in new[] { Web("Pages", "Directory.razor"), Web("Pages", "EmployeeProfile.razor"),
                     Web("Components", "Phone", "Directory", "PeoplePhone.razor"), Web("Components", "Phone", "Directory", "PersonPhone.razor") })
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("<PersonAvatar Nik=", text);
            Assert.DoesNotContain("AvatarPhotos.Style(p.Nik)", text);
            Assert.DoesNotContain("IsFavorite(p.Nik)", text);
        }
        foreach (var file in System.IO.Directory.GetFiles(Web("Pages"), "Directory*"))
            Assert.True(File.ReadLines(file).Count() <= 800, $"{Path.GetFileName(file)} is over 800 lines");
    }
}
