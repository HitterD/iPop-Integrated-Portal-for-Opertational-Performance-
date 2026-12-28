using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static IPop.Tests.LeavePresenceTests;

namespace IPop.Tests;

/// Real /api/chat endpoints + real ChatService + real CalendarLeaveLookup on a loopback host over SQLite, with a seeded company:
/// Rina is on Cuti (label shown); Hana is on a leave type whose label is hidden; Pia's Cuti is Private; Wulan is WFH (not leave);
/// Budi is plain. Only what the chat endpoints never reach (hubs, notes, files) is a stub and the permission check is allow-all.
internal sealed class ChatLeaveWorld : IDisposable
{
    public readonly TestDb T = new();
    public readonly User Me, Rina, Budi, Hidden, Priv, Wfh;
    public readonly ChatRoom Group;
    public readonly Dictionary<string, ChatRoom> Dm = [];

    public static DateTime Day(int offset) => DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(offset), DateTimeKind.Utc);

    public ChatLeaveWorld()
    {
        Me = P("ME-L", "Maya Me");
        Rina = P("RI-L", "Rina Leave"); Budi = P("BU-L", "Budi Plain");
        Hidden = P("HI-L", "Hana Hidden"); Priv = P("PR-L", "Pia Private"); Wfh = P("WF-L", "Wulan Wfh");
        foreach (var u in new[] { Rina, Budi, Hidden, Priv, Wfh })
        {
            var r = T.AddRoom("dm"); T.AddMember(r.Id, Me.Id); T.AddMember(r.Id, u.Id); T.AddMessage(r.Id, u.Id, "hi"); Dm[u.Nik] = r;
        }
        Group = T.AddRoom("group", "Finance team");
        foreach (var u in new[] { Me, Rina, Budi }) T.AddMember(Group.Id, u.Id);
        T.AddMessage(Group.Id, Budi.Id, "hello");

        Leave(T, Rina.Id, Day(-2), Day(3));                                          // Cuti, label shown: on leave
        Leave(T, Priv.Id, Day(-2), Day(3), vis: CalendarVisibility.Private);        // a Private event never reveals leave
        Leave(T, Wfh.Id, Day(-2), Day(3), type: CalendarEventTypes.WfhId);          // WFH does not set Chat on leave
        var quiet = new CalendarEventType { Id = Guid.NewGuid(), Slug = "quiet", Name = "Quiet", Icon = "calendar", Color = "#336699",
            SetChatOnLeave = true, ShowLabelToColleagues = false, IsEnabled = true, CreatedAt = DateTime.UtcNow };
        T.Db.CalendarEventTypes.Add(quiet); T.Db.SaveChanges();
        Leave(T, Hidden.Id, Day(-2), Day(3), type: quiet.Id);                        // label hidden: never "leave", never a back-on day
    }

    public void Dispose() => T.Dispose();

    public User P(string nik, string name) { var u = T.AddUser(nik); u.Name = name; u.PresenceLastSeenAt = DateTime.UtcNow; T.Db.SaveChanges(); return u; }

    public async Task<(WebApplication App, HttpClient Client)> StartAsync()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(T.Options));
        b.Services.AddMemoryCache();
        b.Services.AddScoped<ICalendarLeaveService, CalendarLeaveLookup>();
        b.Services.AddScoped<IChatService>(sp => new ChatService(sp.GetRequiredService<IPopDbContext>(), null, sp.GetRequiredService<ICalendarLeaveService>()));
        b.Services.AddSingleton<IPermissionEvaluator>(new AllowAll());
        b.Services.AddSingleton(DispatchProxy.Create<IChatNotifier, Unused>());
        b.Services.AddSingleton(DispatchProxy.Create<IRealtime, Unused>());
        b.Services.AddSingleton(DispatchProxy.Create<Microsoft.AspNetCore.SignalR.IHubContext<IPop.Api.Notes.NotesHub>, Unused>());
        b.Services.AddSingleton(DispatchProxy.Create<IPop.Application.Notes.INoteService, Unused>());
        b.Services.AddSingleton(DispatchProxy.Create<IPop.Application.Files.IFileAccessService, Unused>());
        b.Services.AddSingleton(DispatchProxy.Create<IPop.Application.Chat.INotificationGateway, Unused>());
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        var app = b.Build();
        // TestDb is one SQLite connection, and SQLite connections are not safe for overlapping use (the Chat client sends the direct
        // and group room lists at once), so the loopback host answers one request at a time; production has a connection pool.
        var gate = new SemaphoreSlim(1, 1);
        app.Use(async (ctx, next) => { await gate.WaitAsync(); try { await next(ctx); } finally { gate.Release(); } });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapChat();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    /// Adds the signed-in user's NIK header, as the test auth scheme expects.
    public sealed class AsUser(string nik) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.TryAddWithoutValidation("X-Test-Nik", nik);
            return base.SendAsync(request, ct);
        }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private class Unused : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? m, object?[]? a) => null;   // never reached by the endpoints under test
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
