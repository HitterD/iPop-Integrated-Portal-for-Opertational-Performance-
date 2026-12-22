using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using DirectoryPage = IPop.Web.Pages.Directory;

namespace IPop.Tests;

/// Review of #198: a refresh keeps the reader's place, a failed reload can be retried from the start, and a refresh
/// only asks for whole pages.
public sealed class DirectoryReloadTests
{
    private sealed class Api : HttpMessageHandler
    {
        public bool Fail;
        public List<string> Lists { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath != "/api/directory/employees" || uri.Query.Contains("favorites=true"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Lists.Add(uri.Query);
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var people = new[] { "BUDI SANTOSO", "CITRA DEWI" }
                .Select(n => new DirectoryEmployeeDto("", n, null, null, null, null, null, null, "", null, null, "off", UserId: Guid.NewGuid())).ToArray();
            var body = JsonSerializer.Serialize(new DirectoryPageDto(2, 1, 120, people), JsonSerializerOptions.Web);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static (BunitContext Ctx, IRenderedComponent<DirectoryPage> Page, Api Api, BunitJSModuleInterop Desk) Desktop()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var desk = ctx.JSInterop.SetupModule("./js/directory-desk.js?v=20261222-desk");
        desk.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupModule(i => i.Identifier == "import" && !i.Arguments[0]!.ToString()!.Contains("directory-desk")).Mode = JSRuntimeMode.Loose;
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://api.test/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var links = new PeopleLinks();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new PhoneState(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(links);
        ctx.Services.AddSingleton(new CalendarLinks(links));
        ctx.Services.AddSingleton(new FavoriteContacts(ctx.JSInterop.JSRuntime, auth));
        ctx.Services.AddSingleton(new CallState(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new PageCache(auth, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<PhotoViewerState>();
        ctx.Services.AddSingleton<OverlayStack>();
        var layout = new MainLayout();
        typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(layout, true);
        var page = ctx.Render<DirectoryPage>(p => p.AddCascadingValue(layout));
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("tr.dx-row").Count));
        return (ctx, page, api, desk);
    }

    private static Task Call(IRenderedComponent<DirectoryPage> page, string method, params object[] args) =>
        page.InvokeAsync(() => (Task)typeof(DirectoryPage).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, args)!);

    [Fact]
    public async Task A_refresh_keeps_the_place_and_a_new_filter_starts_at_the_top()
    {
        var (ctx, page, api, desk) = Desktop();
        using var _ = ctx;
        var before = desk.Invocations["top"].Count;

        await Call(page, "Refresh");   // a status changed: the same list is read again
        Assert.Equal(before, desk.Invocations["top"].Count);
        Assert.Contains("pageSize=120", api.Lists[^1]);

        await Call(page, "SetPresenceFilter", "on");
        Assert.Equal(before + 1, desk.Invocations["top"].Count);
    }

    [Fact]
    public async Task A_failed_reload_says_so_even_for_a_one_page_list_and_retry_reads_from_the_start()
    {
        var (ctx, page, api, _) = Desktop();
        using var __ = ctx;

        api.Fail = true;
        await Call(page, "Refresh");
        Assert.Equal(2, page.FindAll("tr.dx-row").Count);   // the old rows stay
        Assert.Contains("Could not load the directory", page.Find(".dx-retry").TextContent);

        api.Fail = false;
        var asked = api.Lists.Count;
        page.Find(".dx-retry button").Click();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".dx-retry")));
        Assert.StartsWith("?page=1&", api.Lists[asked]);
    }

    [Fact]
    public async Task A_refresh_that_overtakes_a_search_shows_the_new_results_from_the_top()
    {
        var (ctx, page, api, desk) = Desktop();
        using var _ = ctx;
        var before = desk.Invocations["top"].Count;
        typeof(DirectoryPage).GetField("searching", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page.Instance, true);

        await Call(page, "Refresh");
        Assert.Equal(before + 1, desk.Invocations["top"].Count);
        Assert.Contains("pageSize=120", api.Lists[^1]);
    }

    [Fact]
    public async Task A_search_inside_a_unit_names_the_other_departments_only_when_they_have_a_match()
    {
        var (ctx, page, _, _) = Desktop();
        using var __ = ctx;
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string field, object? value) => typeof(DirectoryPage).GetField(field, Private)!.SetValue(page.Instance, value);
        Task Draw() => page.InvokeAsync(() => { typeof(ComponentBase).GetMethod("StateHasChanged", Private)!.Invoke(page.Instance, null); });
        string[] Headings() => [.. page.FindAll("tr.dir-unit-row").Select(h => string.Join(' ', h.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))];

        Set("selection", Activator.CreateInstance(typeof(DirectoryPage).GetNestedType("TreeSelection", BindingFlags.NonPublic)!,
            "dept", "PRD", "Production", "KRW"));
        Set("shownInScope", 2);
        await Draw();
        Assert.Equal(["In Production 2"], Headings());

        Set("total", 3);   // one more match outside the unit, not loaded yet
        await Draw();
        Assert.Equal(["In Production 2", "Other departments 1"], Headings());
    }

    /// Spec 380: while searching, the filter label names the chosen unit (the title says "Results"), not its parent.
    [Fact]
    public async Task The_filter_label_names_the_chosen_unit_while_the_title_does_not()
    {
        var (ctx, page, _, _) = Desktop();
        using var __ = ctx;
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string field, object? value) => typeof(DirectoryPage).GetField(field, Private)!.SetValue(page.Instance, value);
        Task Draw() => page.InvokeAsync(() => { typeof(ComponentBase).GetMethod("StateHasChanged", Private)!.Invoke(page.Instance, null); });

        var tree = (DirectoryNavigation)typeof(DirectoryPage).GetField("navigation", Private)!.GetValue(page.Instance)!;
        tree.Load(new DirectoryStructureNodeDto([new("KRW", "Plant Karawang", 1, [new("PRD", "Production", 1, [])])], 0));
        tree.SelectedKey = "site/KRW/dept/PRD";
        Set("selection", Activator.CreateInstance(typeof(DirectoryPage).GetNestedType("TreeSelection", BindingFlags.NonPublic)!,
            "dept", "PRD", "Production", "KRW"));
        var label = () => (page.Find(".dx-ctx").TextContent.Trim(), page.Find(".dx-ctx").GetAttribute("title"));

        await Draw();
        Assert.Equal("Production", page.Find(".dx-head .card-title").TextContent);
        Assert.Equal(("Plant Karawang", "Plant Karawang"), label());   // under the unit's name: where it is

        Set("shownQ", "budi");
        await Draw();
        Assert.Equal("Results", page.Find(".dx-head .card-title").TextContent);
        Assert.Equal(("Production", "Plant Karawang \u203a Production"), label());

        Set("shownQ", null);
        Set("favOnly", true);
        await Draw();
        Assert.Equal("Production", label().Item1);
    }

    [Theory]
    [InlineData(0, 120)]
    [InlineData(121, 240)]
    [InlineData(4920, 4920)]
    [InlineData(5089, 4920)]
    public void A_refresh_asks_for_whole_pages_only(int loaded, int size)
    {
        Assert.Equal(size, DirectoryPage.RefreshSize(loaded));
        Assert.Equal(0, DirectoryPage.RefreshSize(loaded) % 120);
    }

    [Fact]
    public void The_export_message_counts_the_records_in_the_file()
    {
        var csv = Encoding.UTF8.GetBytes("Name;Location\r\nBudi;A\r\nCitra;\"Floor 1\r\nRoom 2\"\r\n");
        Assert.Equal(2, DirectoryPage.CsvRows(csv));
        Assert.Equal(0, DirectoryPage.CsvRows(Encoding.UTF8.GetBytes("Name;Location\r\n")));
    }
}
