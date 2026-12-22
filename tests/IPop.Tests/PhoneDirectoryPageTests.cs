using System.Net;
using System.Reflection;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using DirectoryPage = IPop.Web.Pages.Directory;

namespace IPop.Tests;

/// The Directory page as a phone renders it: what the page hands to its phone list.
public sealed class PhoneDirectoryPageTests
{
    private sealed class Company(Queue<TaskCompletionSource<HttpResponseMessage>>? dataFix = null, string first = "BUDI SANTOSO") : HttpMessageHandler
    {
        /// Set to put Budi in Production and Citra in another department, both at Karawang.
        public bool Units;

        public static DirectoryEmployeeDto Row(string name) => new("", name, null, null, null, null, null, null, "", null, null, "off", UserId: Guid.NewGuid());

        public static HttpResponseMessage Json<T>(T body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web)) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (Units && path == "/api/directory/structure")
                return Task.FromResult(Json(new DirectoryStructureNodeDto(
                    [new("KRW", "Plant Karawang", 1, [new("PRD", "Production", 1, [])])], 0)));
            if (dataFix is not null && path == "/api/directory/structure")
                return Task.FromResult(Json(new DirectoryStructureNodeDto([], 2, DataFix: 1)));
            if (path != "/api/directory/employees") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (dataFix is not null && request.RequestUri.Query.Contains("dataFix=true"))
            {
                var answer = new TaskCompletionSource<HttpResponseMessage>();
                dataFix.Enqueue(answer);
                return answer.Task;
            }
            var people = new[] { Row(first), Row("CITRA DEWI") };
            if (Units) people = [people[0] with { SiteCode = "KRW", DepartmentCode = "PRD" }, people[1] with { SiteCode = "KRW", DepartmentCode = "HRD" }];
            return Task.FromResult(Json(request.RequestUri.Query.Contains("favorites=true") ? new DirectoryPageDto(0, 1, 120, []) : new DirectoryPageDto(2, 1, 120, people)));
        }
    }

    private static (BunitContext Ctx, IRenderedComponent<DirectoryPage> Page) Phone(Company? company = null, bool admin = false)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupModule(invocation => invocation.Identifier == "import").Mode = JSRuntimeMode.Loose;
        var api = new Uri("http://api.test/");
        var http = new HttpClient(company ?? new Company()) { BaseAddress = api };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        if (admin)
            typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth,
                new DirectoryEmployeeDto("ADM-1", "Adi Admin", null, null, null, null, null, null, "", null, null, "on", Roles: ["Admin"], UserId: Guid.NewGuid()));
        var links = new PeopleLinks();
        var phone = new PhoneState(ctx.JSInterop.JSRuntime);
        phone.OnPhoneChanged(true);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(phone);
        ctx.Services.AddSingleton(links);
        ctx.Services.AddSingleton(new CalendarLinks(links));
        ctx.Services.AddSingleton(new FavoriteContacts(ctx.JSInterop.JSRuntime, auth));
        ctx.Services.AddSingleton(new CallState(auth, http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new PageCache(auth, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<PhotoViewerState>();
        ctx.Services.AddSingleton<OverlayStack>();

        // The page only sets the shell title and search hook on its layout; a layout that is never drawn needs its
        // StateHasChanged to be a no-op.
        var layout = new MainLayout();
        typeof(ComponentBase).GetField("_hasPendingQueuedRender", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(layout, true);
        var cut = ctx.Render<DirectoryPage>(p => p.AddCascadingValue(layout));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".m-directory-row").Count));
        return (ctx, cut);
    }

    [Fact]
    public void Phone_search_uses_the_shared_rules_and_marks_the_match()
    {
        var (ctx, cut) = Phone();
        using var _ = ctx;
        cut.Find(".m-directory-search input").Input("budi ");
        cut.WaitForAssertion(() => Assert.Equal("Budi", cut.Find(".m-directory-row mark").TextContent));
        Assert.Single(cut.FindAll(".m-directory-row"));
        Assert.Equal("Results", cut.Find(".dxm-head b").TextContent);

        // Two letters swapped: forgiven, and said so.
        cut.Find(".m-directory-search input").Input("citar");
        cut.WaitForAssertion(() => Assert.Contains("Closest to", cut.Find(".dxm-head").TextContent));
        Assert.Equal("Citra Dewi", cut.Find(".m-directory-label b").TextContent);

        cut.Find(".m-directory-search input").Input("xqzvw");
        cut.WaitForAssertion(() => Assert.Contains("No one matches", cut.Find(".m-directory-empty").TextContent));
        cut.Find(".m-directory-empty button").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".m-directory-row").Count));
    }

    /// An admin's "Data to fix" is its own download: while it loads or after it fails it must not claim there is nothing
    /// to fix, and an answer that arrives after another chip was tapped is dropped.
    [Fact]
    public async Task Data_to_fix_says_loading_or_failed_and_a_late_answer_is_ignored()
    {
        var waiting = new Queue<TaskCompletionSource<HttpResponseMessage>>();
        var (ctx, cut) = Phone(new Company(waiting), admin: true);
        using var _ = ctx;
        IElement Chip(string text) => cut.FindAll(".dxm-chips button").Single(b => b.TextContent.Trim().StartsWith(text, StringComparison.Ordinal));

        cut.WaitForAssertion(() => Chip("Data to fix"));
        Chip("Data to fix").Click();
        cut.WaitForAssertion(() => Assert.Contains("Loading the list", cut.Markup));
        Assert.DoesNotContain("Nothing to fix", cut.Markup);

        await cut.InvokeAsync(() => waiting.Dequeue().SetResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        cut.WaitForAssertion(() => Assert.Contains("Could not load the list", cut.Markup));
        Assert.DoesNotContain("Nothing to fix", cut.Markup);

        cut.FindAll(".m-directory-note button").Single(b => b.TextContent.Trim() == "Retry").Click();
        cut.WaitForAssertion(() => Assert.Single(waiting));
        Chip("All").Click();
        await cut.InvokeAsync(() => waiting.Dequeue().SetResult(Company.Json(new DirectoryPageDto(1, 1, 500, [Company.Row("333333")]))));
        Assert.Equal("All people", cut.Find(".dxm-head b").TextContent);
        Assert.Equal(2, cut.FindAll(".m-directory-row").Count);
    }

    /// Smoke test of #202: "Other departments 0 / No match in this department" under results that are all in the unit.
    [Fact]
    public void Search_inside_a_department_shows_the_other_departments_only_when_they_have_a_match()
    {
        var (ctx, cut) = Phone(new Company { Units = true });
        using var _ = ctx;
        cut.Find(".dxm-org").Click();
        cut.WaitForElement(".m-directory-twist");
        if (cut.FindAll("[data-node='site/KRW/dept/PRD']").Count == 0) cut.Find(".m-directory-twist").Click();
        cut.WaitForElement("[data-node='site/KRW/dept/PRD']").Click();
        string[] Headings() => [.. cut.FindAll(".m-directory-letter.group").Select(h => $"{h.FirstChild!.TextContent.Trim()} {h.QuerySelector("span")!.TextContent}")];

        cut.Find(".m-directory-search input").Input("budi");
        cut.WaitForAssertion(() => Assert.Equal(["In Production 1"], Headings()));
        Assert.Empty(cut.FindAll(".m-directory-none"));

        // The match is elsewhere: both groups, so the reader knows the unit itself has nobody.
        cut.Find(".m-directory-search input").Input("citra");
        cut.WaitForAssertion(() => Assert.Equal(["In Production 0", "Other departments 1"], Headings()));
        Assert.Single(cut.FindAll(".m-directory-none"));
    }

    [Fact]
    public void Calling_someone_offline_asks_first_with_the_full_name()
    {
        var (ctx, cut) = Phone(new Company(first: "M. R. HIDAYAT"));
        using var _ = ctx;
        cut.FindAll(".m-directory-person")[0].Click();
        cut.WaitForElement("button[data-dx-anchor^='pcall-']").Click();
        cut.WaitForAssertion(() => Assert.Equal("M. R. Hidayat is offline", cut.Find(".dxm-ask h2").TextContent));
    }

    [Fact]
    public void Select_mode_has_its_bar_and_no_export_and_the_header_has_no_export_either()
    {
        var (ctx, cut) = Phone();
        using var _ = ctx;
        cut.Find(".dxm-sel").Click();
        cut.WaitForAssertion(() => Assert.Equal(["Group chat", "Email", "Meeting", "Favorite"], cut.FindAll(".dxm-bulk nav button").Select(b => b.TextContent.Trim())));
        Assert.All(cut.FindAll(".dxm-bulk nav button"), b => Assert.True(b.HasAttribute("disabled")));
        cut.FindAll(".m-directory-person")[0].Click();
        cut.WaitForAssertion(() => Assert.Equal("1 selected", cut.Find(".dxm-bulk b").TextContent));
        Assert.True(cut.FindAll(".dxm-bulk nav button")[0].HasAttribute("disabled"));   // a group needs two people
        cut.FindAll(".m-directory-person")[1].Click();
        cut.WaitForAssertion(() => Assert.False(cut.FindAll(".dxm-bulk nav button")[0].HasAttribute("disabled")));
        Assert.DoesNotContain("Export", cut.Markup);
    }
}
