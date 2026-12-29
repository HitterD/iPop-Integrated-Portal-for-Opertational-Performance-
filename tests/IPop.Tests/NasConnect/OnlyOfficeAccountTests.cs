using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Application.Notifications;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests.NasConnect;

/// A document from "/home" stays with the NAS account it was opened with: "/home" is another folder for another account, so
/// a save that arrives after the user moved to another account could overwrite another file. Real endpoints, a fake DSM and
/// a fake Document Server, all on 127.0.0.1.
public class OnlyOfficeAccountTests
{
    internal const string Secret = "unit-test-onlyoffice-secret-0123456789abcdef";
    internal const string Edited = "the-edited-document";
    internal const string HomeDoc = "/home/a.docx";
    internal const string SharedDoc = "/ict/KPI/a.docx";

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher { public string Hash(string p) => p; public bool Verify(string p, string h) => p == h; }
    private sealed class Quiet : INotificationRealtimeBroadcaster { public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> d, CancellationToken ct = default) => Task.CompletedTask; }

    /// Which notifications no longer wait for something. (The real one ignores "download" until the Notifications part, #371.)
    internal sealed class NeedsSpy : INotificationNeeds
    {
        public readonly List<(Guid User, string Key, string Needs)> Resolved = [];
        public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct) { Resolved.AddRange(userIds.Select(u => (u, targetKey, needs))); return Task.CompletedTask; }
        public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class Pushes : IRealtime
    {
        public readonly List<(string Nik, string Event, object? Payload)> Sent = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => ToUsersAsync([nik], evt, payload, ct);
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default)
        {
            Sent.AddRange(niks.Select(n => (n, evt, payload)));
            return Task.CompletedTask;
        }
    }

    internal sealed class Office : IAsyncDisposable
    {
        public readonly Pushes Pushes = new();
        public readonly NeedsSpy Settled = new();
        /// The Document Server's kept copies ("forgotten" files) and the documents someone has open, by document key.
        public readonly Dictionary<string, string> Copies = [];
        public readonly HashSet<string> Open = [];
        public readonly List<string> Commands = [];
        public bool Down;
        /// Someone opens and closes the document without typing or Save: then the callback has no "notmodified".
        public bool Untouched;
        public IServiceProvider Services => _app.Services;
        public HttpClient Http => _http;
        public void Be(Guid user) => _nik = user == Colleague ? "99702" : user == S.Me ? "99701" : "99703";
        public readonly Guid Stranger;
        public readonly NasAccountSwitchTests.Scene S = new();
        public readonly Guid Colleague;
        private WebApplication _app = null!;
        private HttpClient _http = null!;
        private string _nik = "99701";

        private Office()
        {
            Colleague = S.H.Tdb.AddUser("99702").Id;
            Stranger = S.H.Tdb.AddUser("99703").Id;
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
            b.Services.AddSingleton<IRealtime>(o.Pushes);
            b.Services.AddScoped<INotificationGatewayService>(sp => new NotificationGatewayService(sp.GetRequiredService<IPopDbContext>(), new Hasher(),
                NullLogger<NotificationGatewayService>.Instance, new Quiet()));
            b.Services.AddSingleton<INotificationNeeds>(o.Settled);
            b.Services.AddScoped<KeptEdits>();
            b.Services.AddHttpClient<OnlyOfficeCommands>();
            var app = o._app = b.Build();
            app.Use((http, next) =>
            {
                var id = o._nik == "99701" ? o.S.Me : o._nik == "99702" ? o.Colleague : o.Stranger;
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString()), new Claim("nik", o._nik)], "test"));
                return next(http);
            });
            app.UseAuthorization();
            app.MapOnlyOffice();
            app.MapKeptEdits();
            app.MapPost("/command", o.Command);
            app.MapGet("/cache/files/forgotten/{key}/output.docx/output.docx", (string key) => Results.Text(o.Copies[key]));
            app.MapGet("/cache/files/{**rest}", () => Results.Text(Edited));   // the Document Server
            await app.StartAsync();
            app.Configuration["OnlyOffice:ServerUrl"] = app.Urls.First();
            o._http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return o;
        }

        /// Behaves like the real one (9.4.0): error 1 = no such document or copy.
        private IResult Command(JsonElement body)
        {
            if (Down) return Results.StatusCode(502);
            var c = OnlyOfficeJwt.Validate(body.GetProperty("token").GetString(), Secret, DateTimeOffset.UtcNow, requireExp: true)!.Value;
            var (name, key) = (c.GetProperty("c").GetString()!, c.GetProperty("key").GetString()!);
            lock (Commands) Commands.Add(name + " " + key);
            return name switch
            {
                "info" => Open.Contains(key) ? Results.Json(new { error = 0, users = new[] { "someone" } }) : Results.Json(new { error = 1 }),
                "getForgotten" => Copies.ContainsKey(key) ? Results.Json(new { error = 0, url = $"https://public/onlyoffice/cache/files/forgotten/{key}/output.docx/output.docx?md5=x" }) : Results.Json(new { error = 1 }),
                "deleteForgotten" => Results.Json(new { error = Copies.Remove(key) ? 0 : 1 }),
                _ => Results.Json(new { error = 5 }),
            };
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
            var saved = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetInt32() == 0;
            if (status == 2 && saved) Copies.Remove(Key(config));
            if (status == 2 && !saved) Copies[Key(config)] = Edited;
            return saved;
        }

        public Task<HttpResponseMessage> PostAsync(string url, string key, int status, params Guid[] editors)
        {
            var body = new JsonObject
            {
                ["status"] = status, ["key"] = key, ["url"] = "http://docs/cache/files/data/output.docx",
                // Measured on 9.4.0: "users" is the last one who typed, or whoever closed or saved a document that was opened from a
                // kept copy, typed or not; the history names everyone who typed but is empty for such a document.
                ["actions"] = new JsonArray(editors.TakeLast(1).Select(e => (JsonNode)new JsonObject { ["type"] = status == 6 ? 2 : 0, ["userid"] = e.ToString() }).ToArray()),
                ["users"] = new JsonArray(editors.TakeLast(1).Select(e => (JsonNode)e.ToString()).ToArray()),
                ["history"] = Copies.ContainsKey(key) ? new JsonObject() : new JsonObject { ["changes"] = new JsonArray(editors.Select(e => (JsonNode)new JsonObject { ["user"] = new JsonObject { ["id"] = e.ToString() } }).ToArray()) },
            };
            if (status == 2 && !Untouched) body["notmodified"] = false;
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
