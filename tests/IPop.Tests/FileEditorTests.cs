using System.Net;
using System.Text;
using Bunit;
using Radzen;
using IPop.Web.Components;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// <summary>PR #25 review: the editor page must say why /api/onlyoffice/config refused, and keep working past 24 h.</summary>
public class FileEditorTests
{
    private sealed class Api(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        { Urls.Add(req.RequestUri!.PathAndQuery); return Task.FromResult(reply(req)); }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static IRenderedComponent<FileEditor> Render(BunitContext ctx, Api api, string? mode = null)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var phone = new PhoneState(ctx.JSInterop.JSRuntime); phone.OnPhoneChanged(false);
        ctx.Services.AddSingleton(phone);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        // server/path/mode are [SupplyParameterFromQuery]: they come from the URL.
        ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo("/files/editor?server=spj&path=%2Fteam%2Fplan.docx" + (mode is null ? "" : "&mode=" + mode));
        return ctx.Render<FileEditor>();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"code":"forbidden","message":"You do not have access to this file."}""", "You do not have access to this file.")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"code":"onlyoffice_not_configured","message":"The document editor is not set up yet. Please contact IT."}""", "The document editor is not set up yet. Please contact IT.")]
    public void A_refused_config_shows_the_API_message_not_a_docserver_guess(HttpStatusCode status, string body, string expected)
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new Api(_ => Json(status, body)));
        cut.WaitForAssertion(() => Assert.Contains(expected, cut.Markup));
        Assert.DoesNotContain("localhost:8088", cut.Markup);
        Assert.DoesNotContain("didn't answer", cut.Markup);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.initOnlyOffice");
    }

    [Fact]
    public void A_credential_required_answer_reaches_the_user()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new Api(_ => Json(HttpStatusCode.NotFound, """{"code":"file_not_found","message":"This file no longer exists on the NAS."}""")));
        cut.WaitForAssertion(() => Assert.Contains("This file no longer exists on the NAS.", cut.Markup));
    }

    [Fact]
    public void An_error_without_a_usable_body_still_gets_a_plain_message_with_the_status()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new Api(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));
        cut.WaitForAssertion(() => Assert.Contains("HTTP 502", cut.Markup));
        Assert.DoesNotContain("localhost:8088", cut.Markup);
    }

    [Theory]
    [InlineData(null, "Failed to initialize editor (HTTP 500)")]
    [InlineData("", "Failed to initialize editor (HTTP 500)")]
    [InlineData("<html>Bad gateway</html>", "Failed to initialize editor (HTTP 500)")]
    [InlineData("""{"code":"x"}""", "Failed to initialize editor (HTTP 500)")]
    [InlineData("""{"message":42}""", "Failed to initialize editor (HTTP 500)")]
    [InlineData("""{"message":"Please connect your Synology account."}""", "Please connect your Synology account.")]
    public void ConfigError_prefers_the_API_message(string? body, string expectedStart)
        => Assert.StartsWith(expectedStart, FileEditor.ConfigError(500, body));

    [Fact]
    public void A_good_config_starts_the_editor_on_the_docserver_the_API_named()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new Api(_ => Json(HttpStatusCode.OK, """{"serverUrl":"https://docs.example/onlyoffice","token":"t","document":{"key":"k"}}""")));
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.initOnlyOffice"));
        var call = ctx.JSInterop.Invocations.First(i => i.Identifier == "ipop.initOnlyOffice");
        Assert.Equal("https://docs.example/onlyoffice", call.Arguments[1]);
    }

    [Fact]
    public async Task Full_view_asks_for_view_mode_and_says_nothing_is_saved()
    {
        using var ctx = new BunitContext();
        var api = new Api(_ => Json(HttpStatusCode.OK, """{"serverUrl":"https://docs.example/onlyoffice","document":{}}"""));
        var cut = Render(ctx, api, mode: "view");
        cut.WaitForAssertion(() => Assert.NotEmpty(api.Urls));
        Assert.Contains("mode=view", api.Urls[0]);
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.initOnlyOffice"));
        await cut.InvokeAsync(() => cut.Instance.OnEditorReady());
        Assert.Contains("View only", cut.Markup);
        Assert.DoesNotContain("Saved to NAS", cut.Markup);
    }

    [Fact]
    public async Task The_token_refresh_fetches_a_fresh_config_keeping_view_mode_and_gives_null_when_refused()
    {
        using var ctx = new BunitContext();
        var ok = true;
        var api = new Api(_ => ok ? Json(HttpStatusCode.OK, """{"serverUrl":"https://docs.example/onlyoffice","token":"fresh"}""") : Json(HttpStatusCode.Forbidden, """{"message":"no"}"""));
        var cut = Render(ctx, api, mode: "view");
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipop.initOnlyOffice"));
        api.Urls.Clear();

        var fresh = await cut.InvokeAsync(() => cut.Instance.RefreshEditorConfig());
        Assert.Equal("fresh", fresh!.Value.GetProperty("token").GetString());
        Assert.Contains("mode=view", api.Urls.Single());

        ok = false;
        Assert.Null(await cut.InvokeAsync(() => cut.Instance.RefreshEditorConfig()));
    }

    /// Radzen's virtual grid asks the browser for the size of its viewport (an internal type); give it a window.
    private static void AnswerRadzenGridMeasuring(BunitContext ctx)
    {
        var type = typeof(Radzen.Blazor.RadzenSpreadsheet).Assembly.GetType("Radzen.Blazor.Spreadsheet.VirtualRegion")!;
        var region = Activator.CreateInstance(type, nonPublic: true)!;
        foreach (var name in new[] { "Width", "ScrollWidth" }) type.GetProperty(name)!.SetValue(region, 900d);
        foreach (var name in new[] { "Height", "ScrollHeight" }) type.GetProperty(name)!.SetValue(region, 500d);
        var setup = typeof(BunitJSInteropSetupExtensions).GetMethods().First(m => m.Name == "Setup" && m.IsGenericMethodDefinition
            && m.GetParameters() is [_, { ParameterType: var matcher }, { ParameterType: var flag }] && matcher == typeof(InvocationMatcher) && flag == typeof(bool)).MakeGenericMethod(type);
        var handler = setup.Invoke(null, [ctx.JSInterop, (InvocationMatcher)(i => i.Identifier == "Radzen.createVirtualItemContainer"), false])!;
        handler.GetType().GetMethod("SetResult")!.Invoke(handler, [region]);
    }

    [Fact]
    public void ExcelViewer_parses_again_when_a_different_file_arrives()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddRadzenComponents();
        AnswerRadzenGridMeasuring(ctx);
        var cut = ctx.Render<ExcelViewer>(p => p.Add(x => x.FileName, "a.xlsx").Add(x => x.Bytes, Encoding.UTF8.GetBytes("not a workbook")));
        Assert.Contains("could not be opened", cut.Markup);

        cut.Render(p => p.Add(x => x.FileName, "b.xlsx").Add(x => x.Bytes, ExcelPreviewFixerTests.Package()));
        cut.WaitForAssertion(() => Assert.DoesNotContain("could not be opened", cut.Markup));
        Assert.Contains("rz-spreadsheet", cut.Markup);

        cut.Render(p => p.Add(x => x.Height, "400px"));
        Assert.Contains("rz-spreadsheet", cut.Markup);
    }
}
