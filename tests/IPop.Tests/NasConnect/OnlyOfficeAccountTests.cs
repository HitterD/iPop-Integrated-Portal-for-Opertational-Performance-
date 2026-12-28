using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests.NasConnect;

/// A document from "/home" stays with the NAS account it was opened with: "/home" is another folder for another account, so
/// a save that arrives after the user moved to another account could overwrite another file. Real endpoints, a fake DSM and
/// a fake Document Server, all on 127.0.0.1.
public class OnlyOfficeAccountTests
{
    private const string Secret = "unit-test-onlyoffice-secret-0123456789abcdef";
    private const string Edited = "the-edited-document";
    private const string HomeDoc = "/home/a.docx";
    private const string SharedDoc = "/ict/KPI/a.docx";

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class Office : IAsyncDisposable
    {
        public readonly NasAccountSwitchTests.Scene S = new();
        public readonly Guid Colleague;
        private WebApplication _app = null!;
        private HttpClient _http = null!;
        private string _nik = "99701";

        private Office()
        {
            Colleague = S.H.Tdb.AddUser("99702").Id;
            S.Reply = call => call == "List.getinfo"
                ? """{"success":true,"data":{"files":[{"path":"/x","additional":{"size":7,"time":{"mtime":1765000000}}}]}}""" : null;
        }

        public static async Task<Office> StartAsync()
        {
            var o = new Office();
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Configuration["Jwt:Key"] = "unit-test-jwt-key-0123456789abcdef0123456789";
            b.Configuration["OnlyOffice:JwtSecret"] = Secret;
            b.Services.AddAuthorization();
            b.Services.AddMemoryCache();
            b.Services.AddHttpClient();
            b.Services.AddScoped(_ => new IPopDbContext(o.S.H.Tdb.Options));
            b.Services.AddScoped<IFileAccessService>(_ => o.S.Svc());
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddSingleton(DispatchProxy.Create<IRealtime, MailNikPrivacyTests.NullProxy>());
            var app = o._app = b.Build();
            app.Use((http, next) =>
            {
                var id = o._nik == "99701" ? o.S.Me : o.Colleague;
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim("nik", o._nik)], "test"));
                return next(http);
            });
            app.UseAuthorization();
            app.MapOnlyOffice();
            app.MapGet("/cache/files/{**rest}", () => Results.Text(Edited));   // the Document Server
            await app.StartAsync();
            app.Configuration["OnlyOffice:ServerUrl"] = app.Urls.First();
            o._http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return o;
        }

        public async Task<JsonElement> OpenAsync(string path, bool asColleague = false)
        {
            _nik = asColleague ? "99702" : "99701";
            var res = await _http.GetAsync($"/api/onlyoffice/config?server=spj&path={Uri.EscapeDataString(path)}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadFromJsonAsync<JsonElement>();
        }

        public static string Key(JsonElement config) => config.GetProperty("document").GetProperty("key").GetString()!;
        private static string Local(JsonElement url) => new Uri(url.GetString()!).PathAndQuery;
        public static string CallbackUrl(JsonElement config) => Local(config.GetProperty("editorConfig").GetProperty("callbackUrl"));

        public Task<HttpResponseMessage> DownloadAsync(JsonElement config) => _http.GetAsync(Local(config.GetProperty("document").GetProperty("url")));

        /// The Document Server sends an edited version. True: it was told that the file is saved. False: it keeps the edits.
        public async Task<bool> SaveAsync(JsonElement config, int status = 2, params Guid[] editors)
        {
            var res = await PostAsync(CallbackUrl(config), Key(config), status, editors);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);   // anything else makes the Document Server retry instead
            return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetInt32() == 0;
        }

        public Task<HttpResponseMessage> PostAsync(string url, string key, int status, params Guid[] editors)
        {
            var body = new JsonObject
            {
                ["status"] = status, ["key"] = key, ["url"] = "http://docs/cache/files/data/output.docx",
                ["users"] = new JsonArray(editors.Select(e => (JsonNode)e.ToString()).ToArray()),
            };
            return _http.PostAsJsonAsync(url, new { token = OnlyOfficeJwt.Sign(body, Secret, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)) });
        }

        public async Task SignInColleagueAsync(string account) =>
            Assert.True((await S.Svc().SetCredentialAsync(Colleague, "spj", account, "pw", default)).Ok);

        /// Who overwrote a file, by NAS account.
        public List<string> Uploads => S.Calls.Where(c => c.Call == "Upload.upload" && c.Raw.Contains(Edited)).Select(c => c.Sid.Split('-')[0]).ToList();

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _app.DisposeAsync();
            S.Dispose();
        }
    }

    [Theory]
    [InlineData(2)]   // the last editor closed the document
    [InlineData(6)]   // Save while it is open
    public async Task A_save_does_not_go_to_another_account(int status)
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");

        Assert.False(await o.SaveAsync(doc, status, o.S.Me));

        Assert.Empty(o.S.CallsOf("new"));
        Assert.Empty(o.Uploads);
    }

    [Fact]
    public async Task A_save_stops_when_the_account_changes_while_it_runs()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        o.S.When = ("CheckPermission.write", () => o.S.SignIn("new"));

        Assert.False(await o.SaveAsync(doc));

        Assert.Empty(o.Uploads);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public async Task The_same_account_still_saves_after_signing_in_again(int status)
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("OLD", "pw2");   // DSM account names ignore case

        Assert.True(await o.SaveAsync(doc, status, o.S.Me));

        Assert.Equal(["OLD"], o.Uploads);
    }

    /// The Document Server keeps refused edits under the document key and loads them when the key is opened again.
    [Fact]
    public async Task Back_on_the_first_account_the_same_document_opens_and_saves()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");
        Assert.False(await o.SaveAsync(doc));

        var other = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("old");
        var again = await o.OpenAsync(HomeDoc);

        Assert.NotEqual(Office.Key(doc), Office.Key(other));   // same path, date and size, but another file
        Assert.Equal(Office.Key(doc), Office.Key(again));
        Assert.True(await o.SaveAsync(again));
        Assert.Equal(["old"], o.Uploads);
    }

    [Fact]
    public async Task The_document_is_not_loaded_from_another_account()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        await o.S.SignIn("new");

        Assert.False((await o.DownloadAsync(doc)).IsSuccessStatusCode);

        Assert.Empty(o.S.CallsOf("new"));
    }

    /// Two people, each with a "/home/a.docx" of the same date and size: never one session, and never saved by the other.
    [Fact]
    public async Task A_colleague_with_another_account_neither_joins_nor_saves_a_home_document()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        await o.SignInColleagueAsync("budi");
        var mine = await o.OpenAsync(HomeDoc);
        Assert.NotEqual(Office.Key(mine), Office.Key(await o.OpenAsync(HomeDoc, asColleague: true)));
        await o.S.Svc().ClearCredentialAsync(o.S.Me, "spj", default);

        Assert.False(await o.SaveAsync(mine, 2, o.S.Me, o.Colleague));

        Assert.Empty(o.Uploads);
    }

    /// A shared folder is the same file for every account, so people edit it together and anyone of them can save it.
    [Fact]
    public async Task A_shared_document_is_edited_together_and_saved_by_whoever_may()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        await o.SignInColleagueAsync("budi");
        var mine = await o.OpenAsync(SharedDoc);
        Assert.Equal(Office.Key(mine), Office.Key(await o.OpenAsync(SharedDoc, asColleague: true)));

        await o.S.SignIn("new");
        Assert.True(await o.SaveAsync(mine, 6, o.S.Me, o.Colleague));
        await o.S.Svc().ClearCredentialAsync(o.S.Me, "spj", default);
        Assert.True(await o.SaveAsync(mine, 2, o.S.Me, o.Colleague));

        Assert.Equal(["new", "budi"], o.Uploads);
    }

    [Fact]
    public async Task The_account_in_the_link_cannot_be_changed_or_left_out()
    {
        await using var o = await Office.StartAsync();
        await o.S.SignIn("old");
        var doc = await o.OpenAsync(HomeDoc);
        var url = Office.CallbackUrl(doc);
        Assert.Contains("&account=old", url);
        await o.S.SignIn("new");

        foreach (var forged in new[] { url.Replace("&account=old", ""), url.Replace("&account=old", "&account=new") })
            Assert.Equal(HttpStatusCode.Unauthorized, (await o.PostAsync(forged, Office.Key(doc), 2)).StatusCode);

        Assert.Empty(o.Uploads);
    }
}
