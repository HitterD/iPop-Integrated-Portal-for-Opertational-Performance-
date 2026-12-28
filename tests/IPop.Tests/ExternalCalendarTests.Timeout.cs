using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar.External;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// D7: the server timeout must also cover reading the answer. A CalDAV server that sends the headers and then stops
/// must fail that one account, not freeze the sync of every account behind it. All against a fake server on 127.0.0.1.
public partial class ExternalCalendarTests
{
    private const string HangHref = "/caldav/hang/";
    private const string CutHref = "/caldav/cut/";
    private const string GoodHref = "/caldav/good/";
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task A_hanging_CalDav_body_fails_that_account_only_and_the_next_one_still_syncs()
    {
        await using var server = await FakeServer.StartAsync();
        using var t = new TestDb();
        var stuck = AddServerAccount(t, t.AddUser("100").Id, HangHref, DateTime.UtcNow.AddHours(-2));
        var fine = AddServerAccount(t, t.AddUser("200").Id, GoodHref, DateTime.UtcNow.AddHours(-1));
        await using var services = CalDavServices(t, server);
        var worker = new ExternalCalendarSyncWorker(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<ILogger<ExternalCalendarSyncWorker>>());

        using var stop = new CancellationTokenSource();
        var pass = worker.RunOnceAsync(stop.Token);
        var finished = await Task.WhenAny(pass, Task.Delay(Watchdog)) == pass;
        if (!finished) await stop.CancelAsync();
        Assert.True(finished, "the sync pass is still waiting for the hanging answer");

        Assert.Equal(1, await pass);
        var accounts = await t.Verify().ExternalCalendarAccounts.ToDictionaryAsync(a => a.Id);
        var failed = Assert.Single(ExternalCalendarSync.Calendars(accounts[stuck.Id]));
        Assert.Equal((ExternalCalendarStatus.Failed, "Network timeout"), (failed.Status, failed.Error));
        Assert.Equal(ExternalCalendarStatus.Synced, Assert.Single(ExternalCalendarSync.Calendars(accounts[fine.Id])).Status);
        Assert.Equal(fine.Id, Assert.Single(await t.Verify().CalendarEvents.ToListAsync()).ExternalAccountId);
        // The account lock is free again, so "Sync now" and calendar picking answer instead of queueing forever.
        Assert.Equal(1, ExternalCalendarSync.LockFor(stuck.Id).CurrentCount);
    }

    [Fact]
    public async Task A_CalDav_answer_cut_off_halfway_is_recorded_on_the_calendar_instead_of_thrown()
    {
        await using var server = await FakeServer.StartAsync();
        using var t = new TestDb();
        var a = AddServerAccount(t, t.AddUser("100").Id, CutHref, null);
        await using var services = CalDavServices(t, server);
        using var scope = services.CreateScope();

        var outcome = await scope.ServiceProvider.GetRequiredService<ExternalCalendarSync>().SyncAsync(a.Id, default);

        Assert.Equal(ExternalSyncOutcome.Failed, outcome);
        Assert.Equal(ExternalCalendarStatus.Failed, Assert.Single(ExternalCalendarSync.Calendars(await t.Verify().ExternalCalendarAccounts.SingleAsync())).Status);
    }

    /// Google already reads the whole answer inside HttpClient.Timeout; this keeps it that way.
    [Fact]
    public async Task A_hanging_Google_body_times_out_too()
    {
        await using var server = await FakeServer.StartAsync();
        using var http = new HttpClient(new ToFakeServer(server)) { Timeout = ClientTimeout };
        var google = new HttpGoogleCalendarClient(http, new ExternalCalendarOptions());

        var read = google.ListEventsAsync("token", "me@gmail.com", Today, Today.AddDays(1), default);
        Assert.True(await Task.WhenAny(read, Task.Delay(Watchdog)) == read, "still waiting for the hanging answer");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    private static ExternalCalendarAccount AddServerAccount(TestDb t, Guid userId, string href, DateTime? lastSynced)
    {
        var a = AddAccount(t, userId);
        a.CalendarsJson = ExternalCalendarSync.CalendarsToJson([new(href, "Calendar", true)]);
        a.LastSyncedAt = lastSynced;
        t.Db.SaveChanges();
        return a;
    }

    /// The real registration (AddExternalCalendar), only with a short timeout and trust for the fake server's certificate.
    private static ServiceProvider CalDavServices(TestDb t, FakeServer server)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CalDav:BaseUrl"] = server.Url }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Dp);
        services.AddScoped(_ => new IPopDbContext(t.Options));
        services.AddExternalCalendar(config, outboundWorkers: false);
        services.AddHttpClient<ICalDavClient, HttpCalDavClient>(c => c.Timeout = ClientTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.Thumbprint == server.Thumbprint,
            });
        return services.BuildServiceProvider();
    }

    /// Sends the fixed Google address to the fake server instead.
    private sealed class ToFakeServer(FakeServer server) : DelegatingHandler(new HttpClientHandler
    {
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.Thumbprint == server.Thumbprint,
    })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new Uri(new Uri(server.Url), HangHref);
            return base.SendAsync(request, ct);
        }
    }

    internal sealed class FakeServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly X509Certificate2 _cert;
        public string Url => _app.Urls.First();
        public string Thumbprint => _cert.Thumbprint;

        private FakeServer(WebApplication app, X509Certificate2 cert) => (_app, _cert) = (app, cert);

        public static async Task<FakeServer> StartAsync()
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var cert = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);   // SChannel needs a stored key
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
            var app = builder.Build();
            app.Run(AnswerAsync);
            await app.StartAsync();
            return new FakeServer(app, cert);
        }

        private static async Task AnswerAsync(HttpContext http)
        {
            var start = Today.AddDays(1).AddHours(2);
            var ics = VEvent("u1", "DTSTART:" + Ics(start), "DTEND:" + Ics(start.AddHours(1)));
            var body = Encoding.UTF8.GetBytes("""<?xml version="1.0" encoding="utf-8"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">"""
                + "<d:response><d:propstat><d:prop><c:calendar-data>" + ics + "</c:calendar-data></d:prop></d:propstat></d:response></d:multistatus>");
            var path = http.Request.Path.Value;
            http.Response.StatusCode = 207;
            http.Response.ContentType = "application/xml; charset=utf-8";
            if (path == GoodHref)
            {
                await http.Response.Body.WriteAsync(body);
                return;
            }
            // Headers and the first bytes arrive, the rest never does.
            if (path == CutHref) http.Response.ContentLength = body.Length;
            await http.Response.Body.WriteAsync(body.AsMemory(0, 60));
            await http.Response.Body.FlushAsync();
            if (path == CutHref) { http.Abort(); return; }
            try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
            catch (OperationCanceledException) { }
        }

        public async ValueTask DisposeAsync()
        {
            using var now = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await _app.StopAsync(now.Token);
            await _app.DisposeAsync();
            _cert.Dispose();
        }
    }
}
