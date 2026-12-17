using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Search;
using IPop.Infrastructure.Search.Providers;
using IPop.Web.Components;
using IPop.Web.Components.Chat;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The People list in Ctrl+K and the phone search must really be used. A literal module key ("people") in the palette once
/// never matched the key the API announces ("directory"), so the old 5-row list kept showing while every test, which mocked
/// that same wrong key, stayed green. Here the module list and the pages come from the real SearchService and providers over
/// SQLite, so the keys are whatever the product sends.
public class PeopleSearchWiringTests
{
    private sealed class RealSearchApi(TestDb t, Guid me) : HttpMessageHandler
    {
        public List<string> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            Calls.Add(path + r.RequestUri.Query);
            var svc = new SearchService(t.Verify(), [new DirectorySearchProvider(t.Verify())]);
            object payload = path switch
            {
                "/api/search/modules" => await svc.ModulesAsync(me, ct),
                _ when path.StartsWith("/api/search/modules/") => await ModuleAsync(svc, path, r.RequestUri.Query, ct),
                _ => Array.Empty<object>(),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload, payload.GetType()) };
        }

        private async Task<object> ModuleAsync(SearchService svc, string path, string query, CancellationToken ct)
        {
            var q = System.Web.HttpUtility.ParseQueryString(query);
            var page = await svc.SearchModuleAsync(me, path[(path.LastIndexOf('/') + 1)..], q["q"] ?? "", int.Parse(q["page"] ?? "1"), int.Parse(q["pageSize"] ?? "5"), ct);
            return (object?)page ?? new { };
        }
    }

    private static (TestDb T, User Me) Seed()
    {
        var t = new TestDb();
        var me = t.AddUser("WIRE-ME");
        for (var i = 0; i < 29; i++) { var u = t.AddUser($"WIRE{i:00}"); u.Name = $"Ratna Person {i:00}"; u.Email = $"p{i:00}@ipop.co.id"; }
        var e = t.AddUser("WIRE-EMAIL"); e.Name = "Indah Permatasari"; e.Email = "ratna.indah@ipop.co.id";   // 30 matches in all
        t.Db.SaveChanges();
        return (t, me);
    }

    private static BunitContext Context(RealSearchApi api, bool phone, out CommandPaletteState palette)
    {
        var ctx = new BunitContext { };
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AuthState(new HttpClient(api) { BaseAddress = new("http://localhost/") }, ctx.JSInterop.JSRuntime));
        var ph = new PhoneState(ctx.JSInterop.JSRuntime); ph.OnPhoneChanged(phone); ctx.Services.AddSingleton(ph);
        palette = new CommandPaletteState(); ctx.Services.AddSingleton(palette);
        ctx.Services.AddSingleton(new PeopleLinks()); ctx.Services.AddSingleton(new OverlayStack());
        return ctx;
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task The_module_list_from_the_real_service_names_People_the_way_the_palette_expects()
    {
        var (t, me) = Seed();
        using var _ = t;
        var modules = await new SearchService(t.Verify(), [new DirectorySearchProvider(t.Verify())]).ModulesAsync(me.Id);
        Assert.Contains(modules, m => m.Key == SearchModules.Directory && m.Label == "People");
        Assert.Equal("directory", SearchModules.Directory);
    }

    [Fact]
    public async Task Ctrl_k_All_uses_the_People_list_all_matches_20_a_page_and_the_next_page_on_scroll()
    {
        var (t, me) = Seed();
        using var _ = t;
        var api = new RealSearchApi(t, me.Id);
        using var ctx = Context(api, phone: false, out var palette);
        var cut = ctx.Render<CommandPalette>();
        await cut.InvokeAsync(palette.Open);
        cut.WaitForElement("input[aria-label='Search']").Input("ratna");

        cut.WaitForAssertion(() => Assert.Equal("People · 30", cut.Find(".ppl-head span[aria-hidden]").TextContent), Wait);
        cut.WaitForAssertion(() => Assert.Equal(20, cut.FindAll(".ppl .cp-row").Count), Wait);   // not the 5-row preview
        Assert.DoesNotContain(cut.FindAll(".cp-more"), b => b.TextContent.Contains("in People"));
        Assert.Contains(api.Calls, c => c.Contains("/api/search/modules/directory") && c.Contains("pageSize=20"));

        // the list asks for the next page when it is scrolled near its end (the sentinel calls NearEnd)
        await cut.InvokeAsync(() => cut.FindComponent<PeopleScroll>().Instance.NearEnd());
        cut.WaitForAssertion(() => Assert.Equal(30, cut.FindAll(".ppl .cp-row").Count), Wait);
        Assert.Single(api.Calls, c => c.Contains("/api/search/modules/directory") && c.Contains("page=2"));
    }

    [Fact]
    public async Task The_People_tab_appends_on_scroll_instead_of_a_Show_more_button()
    {
        var (t, me) = Seed();
        using var _ = t;
        var api = new RealSearchApi(t, me.Id);
        using var ctx = Context(api, phone: false, out var palette);
        var cut = ctx.Render<CommandPalette>();
        await cut.InvokeAsync(palette.Open);
        cut.WaitForElement("input[aria-label='Search']").Input("ratna");
        cut.WaitForAssertion(() => Assert.Equal(20, cut.FindAll(".ppl .cp-row").Count), Wait);

        cut.FindAll(".cp-chip").First(c => c.TextContent.Contains("People")).Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".ppl-bounded")), Wait);   // the whole list in the palette's own box
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Show more");
        await cut.InvokeAsync(() => cut.FindComponent<PeopleScroll>().Instance.NearEnd());
        cut.WaitForAssertion(() => Assert.Equal(30, cut.FindAll(".ppl .cp-row").Count), Wait);
    }

    [Fact]
    public async Task The_phone_search_uses_the_same_People_list()
    {
        var (t, me) = Seed();
        using var _ = t;
        var api = new RealSearchApi(t, me.Id);
        using var ctx = Context(api, phone: true, out var palette);
        var cut = ctx.Render<CommandPalette>();
        await cut.InvokeAsync(palette.Open);
        cut.WaitForElement("input[aria-label='Search']").Input("ratna");

        cut.WaitForAssertion(() => Assert.Equal("People · 30", cut.Find(".m-search .ppl-head span[aria-hidden]").TextContent), Wait);
        cut.WaitForAssertion(() => Assert.Equal(20, cut.FindAll(".m-search .ppl .m-search-hit").Count), Wait);
        await cut.InvokeAsync(() => cut.FindComponent<PeopleScroll>().Instance.NearEnd());
        cut.WaitForAssertion(() => Assert.Equal(30, cut.FindAll(".m-search .ppl .m-search-hit").Count), Wait);
    }
}
