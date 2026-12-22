using System.Net;
using System.Reflection;
using System.Text.Json;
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
    private sealed class Company : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path != "/api/directory/employees") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var people = new[] { "BUDI SANTOSO", "CITRA DEWI" }
                .Select(n => new DirectoryEmployeeDto(n, n, null, null, null, null, null, null, "", null, null, "off", UserId: Guid.NewGuid())).ToArray();
            var body = request.RequestUri.Query.Contains("favorites=true") ? new DirectoryPageDto(0, 1, 120, []) : new DirectoryPageDto(2, 1, 120, people);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web)) });
        }
    }

    private static (BunitContext Ctx, IRenderedComponent<DirectoryPage> Page) Phone()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupModule(invocation => invocation.Identifier == "import").Mode = JSRuntimeMode.Loose;
        var api = new Uri("http://api.test/");
        var http = new HttpClient(new Company()) { BaseAddress = api };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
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

    [Fact]
    public void Select_mode_has_its_bar_and_no_export_and_the_header_has_no_export_either()
    {
        var (ctx, cut) = Phone();
        using var _ = ctx;
        cut.Find(".dxm-sel").Click();
        Assert.Equal(["Group chat", "Email", "Meeting", "Favorite"], cut.FindAll(".dxm-bulk nav button").Select(b => b.TextContent.Trim()));
        Assert.All(cut.FindAll(".dxm-bulk nav button"), b => Assert.True(b.HasAttribute("disabled")));
        cut.FindAll(".m-directory-person")[0].Click();
        Assert.Equal("1 selected", cut.Find(".dxm-bulk b").TextContent);
        Assert.True(cut.FindAll(".dxm-bulk nav button")[0].HasAttribute("disabled"));   // a group needs two people
        cut.FindAll(".m-directory-person")[1].Click();
        Assert.False(cut.FindAll(".dxm-bulk nav button")[0].HasAttribute("disabled"));
        Assert.DoesNotContain("Export", cut.Markup);
    }
}
