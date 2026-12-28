using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using IPop.Api.Endpoints;
using IPop.Application.Files;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Infrastructure.Files;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests.NasConnect;

/// The plain folder listings over the real endpoint map, with a NAS that is down: GET /api/files (the "attach from NAS"
/// picker in Mail) and GET /api/files/recycle (a folder inside a Recycle Bin).
public class NasFolderEndpointTests(ITestOutputHelper output)
{
    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private static FileAccessService Svc(NasHarness h, LoopbackNas nas) =>
        new(new IPopDbContext(h.Tdb.Options), nas.Gateway, h.Protector, h.Cfg, h.Log, h.Cache);

    private static async Task<(WebApplication App, HttpClient Http)> StartAsync(NasHarness h, LoopbackNas nas, Guid me)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddAuthorization();
        b.Services.AddScoped(_ => new IPopDbContext(h.Tdb.Options));
        b.Services.AddScoped<IFileAccessService>(_ => Svc(h, nas));
        b.Services.AddScoped<FilePlacement>();
        b.Services.AddSingleton<BulkZipStore>();
        b.Services.AddSingleton(new FileAuditQueue());
        b.Services.AddDataProtection();
        b.Services.AddSingleton<PreviewCache>();   // the preview endpoint of the same group; not called here
        b.Services.AddSingleton(DispatchProxy.Create<IPop.Application.Documents.IWordDocumentService, MailNikPrivacyTests.NullProxy>());
        b.Services.AddSingleton(DispatchProxy.Create<IPop.Application.Documents.IPresentationService, MailNikPrivacyTests.NullProxy>());
        b.Services.AddSingleton(DispatchProxy.Create<IPop.Application.Documents.ISpreadsheetService, MailNikPrivacyTests.NullProxy>());
        b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
        b.Services.AddSingleton(DispatchProxy.Create<IRealtime, MailNikPrivacyTests.NullProxy>());
        var app = b.Build();
        app.Use((http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, me.ToString()), new Claim("nik", "99701")], "test"));
            return next(http);
        });
        app.UseAuthorization();
        app.MapFiles();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<Guid> SignedIn(NasHarness h)
    {
        var user = h.Tdb.AddUser("99701");
        await h.Svc().SetCredentialAsync(user.Id, "krw", "u", "pw", default);   // leaves a live session
        return user.Id;
    }

    [Theory]
    [InlineData("/api/files?server=krw&path=")]
    [InlineData("/api/files/recycle?server=krw&path=/share/%23recycle")]
    public async Task Clicking_on_while_the_nas_is_down_waits_once(string url)
    {
        using var h = new NasHarness();
        using var nas = new LoopbackNas { Dead = true };
        var (app, http) = await StartAsync(h, nas, await SignedIn(h));
        await using var _ = app;
        using var __ = http;

        var bodies = new List<string>();
        var waits = new List<TimeSpan>();
        foreach (var folder in new[] { "/a", "/b", "/c" })
        {
            var sw = Stopwatch.StartNew();
            var res = await http.GetAsync(url + folder);
            waits.Add(sw.Elapsed);
            output.WriteLine($"{url}{folder}: {(int)res.StatusCode} after {sw.Elapsed.TotalSeconds:0.0} s, connects so far: {nas.Connects}");
            Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
            bodies.Add(await res.Content.ReadAsStringAsync());
        }

        Assert.All(waits.Skip(1), w => Assert.InRange(w, TimeSpan.Zero, TimeSpan.FromSeconds(1.5)));
        Assert.Equal(1, nas.Connects);
        Assert.Single(bodies.Distinct());   // the same answer, only sooner
    }

    [Fact]
    public async Task A_running_job_still_lists_its_folder_for_real_and_that_ends_the_mark()
    {
        using var h = new NasHarness();
        using var nas = new LoopbackNas();
        var me = await SignedIn(h);
        h.Cache.MarkUnreachable("krw", DateTime.UtcNow, "timeout", noConnection: true);

        await Svc(h, nas).ListFolderAsync(me, "krw", "/a", default);   // transfers, zips and safe moves

        Assert.Equal(1, nas.Connects);
        Assert.False(h.Cache.IsUnreachable("krw", DateTime.UtcNow));
    }
}
