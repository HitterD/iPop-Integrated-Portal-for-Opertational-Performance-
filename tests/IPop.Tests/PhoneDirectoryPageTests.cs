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

    [Fact]
    public void Phone_search_marks_the_match_and_the_letter_index_is_there_without_a_search()
    {
        using var ctx = new BunitContext();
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
        Assert.NotNull(cut.Find("a[aria-label='Jump to B']"));

        cut.Find(".m-directory-search input").Input("budi ");
        Assert.Equal("Budi", cut.Find(".m-directory-row mark").TextContent);
        Assert.Empty(cut.FindAll(".m-directory-index"));
    }
}
