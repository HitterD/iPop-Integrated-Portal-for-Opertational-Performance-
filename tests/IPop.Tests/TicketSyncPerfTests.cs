using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Application.Tickets;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Tickets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// What iPop asks a fake iDesk on 127.0.0.1 for: POST /api/tickets/sync (and what the person waits for), and the
/// calendar pass after a start.
public class TicketSyncPerfTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Sync_does_not_read_closed_or_cancelled_installations_again()
    {
        using var t = new TestDb();
        var u = t.AddUser("U1");
        Add(t, u, "T-CLOSED", TicketStatus.Closed);
        Add(t, u, "T-CANCELLED", TicketStatus.Cancelled);
        Add(t, u, "T-OPEN", TicketStatus.InProgress);
        await using var idesk = await FakeIdesk.StartAsync();
        idesk.Status = TicketStatus.Resolved;
        await using var host = await Host.StartAsync(t, idesk);

        await host.SyncAsync(u);
        await host.Changed(1);
        await Task.Delay(300);

        Assert.Equal(["T-OPEN"], idesk.Read);

        // Just read: opening the page again asks iDesk for the list only.
        await host.SyncAsync(u);
        await Task.Delay(300);
        Assert.Equal(["T-OPEN"], idesk.Read);
    }

    [Fact]
    public async Task Sync_answers_before_iDesk_has_answered_for_each_ticket()
    {
        using var t = new TestDb();
        var u = t.AddUser("U1");
        Add(t, u, "T-1", TicketStatus.InProgress);
        Add(t, u, "T-2", TicketStatus.InProgress);
        await using var idesk = await FakeIdesk.StartAsync();
        idesk.Status = TicketStatus.Resolved;
        var gate = idesk.Hold();
        await using var host = await Host.StartAsync(t, idesk);

        TicketListDto list;
        try { list = await host.SyncAsync(u).WaitAsync(Patience); }
        finally { gate.TrySetResult(); }

        Assert.All(list.Tickets, x => Assert.Equal(TicketStatus.InProgress, x.Status));
        // What iDesk then says reaches the page as tickets.changed, one per ticket.
        await host.Changed(2);
        using var db = t.Verify();
        Assert.All(await db.Tickets.ToListAsync(), x => Assert.Equal(TicketStatus.Resolved, x.Status));
        Assert.Equal(["T-1", "T-2"], idesk.Read.Order());
    }

    [Fact]
    public async Task A_ticket_iDesk_no_longer_has_still_leaves_the_list()
    {
        using var t = new TestDb();
        var u = t.AddUser("U1");
        Add(t, u, "T-GONE", TicketStatus.InProgress);
        await using var idesk = await FakeIdesk.StartAsync();
        idesk.Gone = true;
        await using var host = await Host.StartAsync(t, idesk);

        await host.SyncAsync(u);
        await host.Changed(1);

        Assert.Empty((await host.SyncAsync(u)).Tickets);
    }

    // ── The calendar pass after a start ───────────────────────────────────

    [Fact]
    public async Task A_start_right_after_a_good_pass_skips_it()
    {
        await using var rig = await Calendar.StartAsync(users: 3);
        Assert.True(await rig.Worker.StartPassDueAsync(DateTime.UtcNow, default));   // never ran: the first backfill

        Assert.Equal(3, await rig.Worker.RunOnceAsync(default));

        Assert.False(await rig.Worker.StartPassDueAsync(DateTime.UtcNow, default));
        Assert.Equal(3, rig.Idesk.Bookings);
    }

    [Fact]
    public async Task A_start_runs_the_pass_once_02_00_WIB_has_gone_by_without_one()
    {
        await using var rig = await Calendar.StartAsync(users: 3);
        await rig.Worker.RunOnceAsync(default);
        var now = DateTime.UtcNow;
        var nightly = now + IdeskCalendarWorker.UntilNextRun(now);

        Assert.False(await rig.Worker.StartPassDueAsync(nightly.AddMinutes(-1), default));
        Assert.True(await rig.Worker.StartPassDueAsync(nightly.AddMinutes(1), default));
    }

    [Fact]
    public async Task A_start_after_an_outage_longer_than_iDesk_retries_runs_the_pass_until_one_succeeds()
    {
        await using var rig = await Calendar.StartAsync(users: 3);
        await rig.Worker.RunOnceAsync(default);
        await rig.Worker.MarkAliveAsync(DateTime.UtcNow, default);
        Assert.False(await rig.Worker.StartPassDueAsync(DateTime.UtcNow.AddMinutes(10), default));   // a deploy

        await rig.Worker.MarkAliveAsync(DateTime.UtcNow.AddHours(-3), default);
        Assert.True(await rig.Worker.StartPassDueAsync(DateTime.UtcNow, default));

        // Restarted again before the pass finished: still owed.
        await rig.Worker.MarkAliveAsync(DateTime.UtcNow, default);
        Assert.True(await rig.Worker.StartPassDueAsync(DateTime.UtcNow, default));
    }

    [Theory]
    [InlineData(3)]    // iDesk answers for nobody
    [InlineData(30)]   // enough failures that the pass gives up
    public async Task A_pass_iDesk_did_not_answer_is_tried_again_at_the_next_start(int users)
    {
        await using var rig = await Calendar.StartAsync(users);
        rig.Idesk.Gone = true;

        Assert.Equal(0, await rig.Worker.RunOnceAsync(default));

        Assert.True(await rig.Worker.StartPassDueAsync(DateTime.UtcNow, default));
    }

    private sealed class Calendar(TestDb t, FakeIdesk idesk, ServiceProvider sp) : IAsyncDisposable
    {
        public FakeIdesk Idesk => idesk;
        public IdeskCalendarWorker Worker { get; } =
            new(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<IdeskCalendarWorker>.Instance);

        public static async Task<Calendar> StartAsync(int users)
        {
            var t = new TestDb();
            for (var i = 0; i < users; i++) t.AddUser($"U{i:D4}");
            var idesk = await FakeIdesk.StartAsync();
            var options = new IdeskOptions { BaseUrl = idesk.Url, ClientSecret = new string('k', 32) };
            var services = new ServiceCollection();
            services.AddScoped(_ => new IPopDbContext(t.Options));
            services.AddSingleton<IIdeskClient>(new HttpIdeskClient(new HttpClient(), options, NullLogger<HttpIdeskClient>.Instance));
            services.AddScoped(x => new IdeskCalendarSync(x.GetRequiredService<IPopDbContext>(), x.GetRequiredService<IIdeskClient>(), null, null));
            return new Calendar(t, idesk, services.BuildServiceProvider());
        }

        public async ValueTask DisposeAsync() { await sp.DisposeAsync(); await idesk.DisposeAsync(); t.Dispose(); }
    }

    /// An installation filed in iPop: iDesk's per-person list leaves these out, so sync asks for each by number.
    private static void Add(TestDb t, User u, string number, string status)
    {
        t.Db.Tickets.Add(new Ticket
        {
            Id = Guid.NewGuid(), UserId = u.Id, Provider = TicketService.Provider, Origin = TicketService.OriginIpop,
            IdeskTicketId = Guid.NewGuid().ToString(), TicketNumber = number, Status = status, Priority = "LOW",
            Module = "it-support", ModuleName = "IT Support", Category = TicketService.HardwareInstallation,
            Title = number, Description = "d", CreatedAt = DateTime.UtcNow.AddDays(-3), UpdatedAt = DateTime.UtcNow.AddDays(-3),
        });
        t.Db.SaveChanges();
    }

    // ── A fake iDesk on 127.0.0.1 ─────────────────────────────────────────

    private sealed class FakeIdesk : IAsyncDisposable
    {
        private WebApplication _app = default!;
        private TaskCompletionSource? _gate;
        public string Url { get; private set; } = "";
        public ConcurrentQueue<string> Read { get; } = new();
        public string Status { get; set; } = TicketStatus.InProgress;
        /// Ticket and booking reads answer that iDesk has no such thing.
        public bool Gone { get; set; }
        public int Bookings;

        /// Single-ticket reads wait until the returned source is completed.
        public TaskCompletionSource Hold() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<FakeIdesk> StartAsync()
        {
            var fake = new FakeIdesk();
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            var app = fake._app = b.Build();
            app.MapGet("/modules", () => Results.Json(Array.Empty<object>()));
            app.MapGet("/tickets", () => Results.Json(Array.Empty<object>()));
            app.MapGet("/zoom-bookings", () =>
            {
                Interlocked.Increment(ref fake.Bookings);
                return fake.Gone ? Results.StatusCode(503) : Results.Json(Array.Empty<object>());
            });
            app.MapGet("/tickets/{number}", async (string number) =>
            {
                fake.Read.Enqueue(number);
                var missing = Results.Json(IdeskContract.NotFoundBody(number, "/tickets/" + number), statusCode: 404);
                // Sync and reconcile read by number: an id here would be a change of behaviour.
                if (IdeskContract.IsId(number)) return missing;
                if (fake._gate is { } gate) await gate.Task;
                if (fake.Gone) return missing;
                return Results.Json(new
                {
                    ticketId = IdeskContract.IdFor(number), ticketNumber = number, origin = "IPOP", status = fake.Status, priority = "LOW",
                    module = "it-support", category = TicketService.HardwareInstallation, title = number,
                    createdAt = DateTime.UtcNow.AddDays(-3), updatedAt = DateTime.UtcNow,
                });
            });
            await app.StartAsync();
            fake.Url = app.Urls.First() + "/";
            return fake;
        }

        public async ValueTask DisposeAsync() { _gate?.TrySetResult(); await _app.StopAsync(); await _app.DisposeAsync(); }
    }

    // ── The real endpoint, service and iDesk client ───────────────────────

    private sealed class Host(WebApplication app, HttpClient http, Recorder recorder) : IAsyncDisposable
    {
        public async Task<TicketListDto> SyncAsync(User u)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/tickets/sync?state=all");
            req.Headers.Add("X-Nik", u.Nik);
            var res = await http.SendAsync(req);
            res.EnsureSuccessStatusCode();
            return (await res.Content.ReadFromJsonAsync<TicketListDto>())!;
        }

        /// Waits for the given number of per-ticket tickets.changed pushes, each with its badge count (the last thing sent).
        public async Task Changed(int count)
        {
            for (var i = 0; i < count; i++) Assert.True(await recorder.Done.WaitAsync(Patience), "no tickets.changed");
        }

        public static async Task<Host> StartAsync(TestDb t, FakeIdesk idesk)
        {
            var recorder = new Recorder();
            var options = new IdeskOptions { BaseUrl = idesk.Url, ClientSecret = new string('k', 32) };
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddSingleton(options);
            b.Services.AddSingleton<IIdeskClient>(new HttpIdeskClient(new HttpClient(), options, NullLogger<HttpIdeskClient>.Instance));
            b.Services.AddScoped<ITicketService>(sp => new TicketService(sp.GetRequiredService<IPopDbContext>(),
                sp.GetRequiredService<IIdeskClient>(), new TicketModuleCache(), null!, recorder));
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization();
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapTickets();
            await app.StartAsync();
            var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
            return new Host(app, http, recorder);
        }

        public async ValueTask DisposeAsync() { http.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class Recorder : IRealtime
    {
        public SemaphoreSlim Done { get; } = new(0);
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default)
        {
            if (evt == RealtimeEvents.BadgeChanged) Done.Release();
            return Task.CompletedTask;
        }
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("nik", Request.Headers["X-Nik"].ToString())], "test")), "test")));
    }
}
