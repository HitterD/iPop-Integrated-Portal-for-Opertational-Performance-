using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using IPop.Api.Calls;
using IPop.Api.Endpoints;
using IPop.Application.Calls;
using IPop.Application.Rbac;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Notifications.Push;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Office rule: a NIK is admin-only, filtered on the SERVER. Real /api/calls endpoints on a loopback host (same seam as
/// ChatPeopleEndpointTests) plus the /hubs/calls broadcast: a non-admin never receives another person's NIK in history,
/// room state or a LiveKit identity, an admin still does, and call back / add person work by user id.
public class CallNikPrivacyTests
{
    private const string PeerNik = "NIK-PEER-7781", AdminNik = "NIK-ADM-5521", MeNik = "NIK-ME-3307", ThirdNik = "NIK-THIRD-9902";

    [Fact]
    public async Task History_gives_a_non_admin_the_peer_user_id_and_photo_but_never_the_NIK()
    {
        using var t = new TestDb();
        var me = U(t, MeNik);
        var peer = U(t, PeerNik); peer.PhotoPath = "0f6c1a52-55e8-4e3c-9d0b-5f1d2b3a4c5d"; t.Db.SaveChanges();
        await EndedCallAsync(t, me.Id, peer.Id);
        await using var h = await Host.StartAsync(t);

        var raw = await (await h.Get("/api/calls/history", MeNik)).Content.ReadAsStringAsync();
        Assert.DoesNotContain(PeerNik, raw);
        var row = JsonDocument.Parse(raw).RootElement.GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("peerNik").ValueKind);
        Assert.Equal(peer.Id, row.GetProperty("peerUserId").GetGuid());
        Assert.Equal(peer.PhotoPath, row.GetProperty("peerPhotoId").GetString());
    }

    [Fact]
    public async Task History_still_gives_an_admin_the_NIK()
    {
        using var t = new TestDb();
        var admin = U(t, AdminNik, admin: true);
        var peer = U(t, PeerNik);
        await EndedCallAsync(t, admin.Id, peer.Id);
        await using var h = await Host.StartAsync(t);

        var row = JsonDocument.Parse(await (await h.Get("/api/calls/history", AdminNik)).Content.ReadAsStringAsync())
            .RootElement.GetProperty("items")[0];
        Assert.Equal(PeerNik, row.GetProperty("peerNik").GetString());
        Assert.Equal(peer.Id, row.GetProperty("peerUserId").GetGuid());
    }

    [Fact]
    public async Task Calling_back_by_user_id_rings_the_peer_and_only_the_viewers_own_NIK_leaves_the_server()
    {
        using var t = new TestDb();
        var me = U(t, MeNik);
        var peer = U(t, PeerNik);
        await using var h = await Host.StartAsync(t);

        // Call back from Recents: the row carries the user id, not a NIK.
        var created = await h.Send(HttpMethod.Post, "/api/calls", MeNik, new { peerNik = peer.Id.ToString() });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var raw = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain(PeerNik, raw);
        var room = JsonSerializer.Deserialize<CallRoomDto>(raw, Host.Web)!;
        Assert.Equal(MeNik, room.Participants.Single(p => p.UserId == me.Id).Nik);   // older clients find "me" by it
        // "" not null: an older client keys a Dictionary by it (GroupMedia.GetValueOrDefault(p.Nik) throws on null).
        Assert.Equal("", room.Participants.Single(p => p.UserId == peer.Id).Nik);
        Assert.DoesNotContain("\"nik\":null", raw);

        // The ringing callee: GET /ringing, GET /{id}, and its hub copy are shaped for them.
        foreach (var path in new[] { "/api/calls/ringing", $"/api/calls/{room.Id}" })
        {
            var seen = await (await h.Get(path, PeerNik)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(MeNik, seen);
            Assert.Contains(PeerNik, seen);
        }
        Assert.DoesNotContain(PeerNik, h.Hub.JsonFor(me.Id));
        Assert.DoesNotContain(MeNik, h.Hub.JsonFor(peer.Id));

        // Answer over REST: the response and GET /active stay shaped too.
        var accepted = await (await h.Send(HttpMethod.Post, "/api/calls/signal", PeerNik, new { callId = room.Id, action = "accept" })).Content.ReadAsStringAsync();
        Assert.DoesNotContain(MeNik, accepted);
        Assert.DoesNotContain(PeerNik, await (await h.Get("/api/calls/active", MeNik)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_admin_still_receives_every_NIK_in_room_state_and_its_hub_copy()
    {
        using var t = new TestDb();
        var admin = U(t, AdminNik, admin: true);
        var peer = U(t, PeerNik);
        await using var h = await Host.StartAsync(t);

        var raw = await (await h.Send(HttpMethod.Post, "/api/calls", AdminNik, new { peerNik = peer.Id.ToString() })).Content.ReadAsStringAsync();
        Assert.Contains(PeerNik, raw);
        Assert.Contains(PeerNik, h.Hub.JsonFor(admin.Id));
        Assert.DoesNotContain(AdminNik, h.Hub.JsonFor(peer.Id));
    }

    [Fact]
    public async Task Add_person_by_user_id_works_and_the_LiveKit_identity_is_the_user_id()
    {
        using var t = new TestDb();
        var me = U(t, MeNik);
        var peer = U(t, PeerNik);
        var third = U(t, ThirdNik);
        await using var h = await Host.StartAsync(t);
        var room = (await h.Send(HttpMethod.Post, "/api/calls", MeNik, new { peerNik = peer.Id.ToString() })).Content.ReadFromJsonAsync<CallRoomDto>(Host.Web);
        var id = (await room)!.Id;
        await h.Send(HttpMethod.Post, "/api/calls/signal", PeerNik, new { callId = id, action = "accept" });

        var res = await h.Send(HttpMethod.Post, $"/api/calls/{id}/invite", MeNik, new { nik = third.Id.ToString() });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var raw = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain(PeerNik, raw);
        Assert.DoesNotContain(ThirdNik, raw);
        var dto = JsonSerializer.Deserialize<CallRoomDto>(raw, Host.Web)!;
        Assert.Equal(CallParticipantStatus.Invited, dto.Participants.Single(p => p.UserId == third.Id).Status);
        Assert.Equal($"{dto.LiveKitRoom}|{me.Id}", dto.LiveKitToken);   // FakeLiveKit token = room|identity
        Assert.DoesNotContain(ThirdNik, h.Hub.JsonFor(peer.Id));
        Assert.DoesNotContain(PeerNik, h.Hub.JsonFor(third.Id));
        Assert.Contains(ThirdNik, h.Hub.JsonFor(third.Id));   // their own
    }

    [Fact]
    public async Task An_older_client_adding_a_person_by_NIK_still_works()
    {
        using var t = new TestDb();
        var me = U(t, MeNik);
        var peer = U(t, PeerNik);
        var third = U(t, ThirdNik);
        var svc = new CallService(t.Verify());
        var id = (await svc.CreateCallAsync(me.Id, new CreateCallRequest(PeerNik), default)).Room!.Id;
        await svc.SignalAsync(peer.Id, new CallSignalRequest(id, "accept"), default);

        var res = await new CallService(t.Verify()).InviteAsync(me.Id, id, ThirdNik, default);
        Assert.True(res.Success);
        Assert.Contains(res.Room!.Participants, p => p.UserId == third.Id);
    }

    [Fact]
    public void ForViewer_keeps_only_the_viewers_own_NIK_unless_admin()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var room = new CallRoomDto(Guid.NewGuid(), CallKind.User, CallStatus.Active, null, a, DateTime.UtcNow, null, null, null,
            [new CallParticipantDto(a, "A1", "Ana", "accepted", false, false, null), new CallParticipantDto(b, "B1", "Budi", "accepted", false, false, null, PhotoId: "p1")]);
        var shaped = CallPrivacy.ForViewer(room, a, admin: false);
        Assert.Equal(["A1", ""], shaped.Participants.Select(p => p.Nik));
        Assert.Equal("p1", shaped.Participants[1].PhotoId);
        // What a tab still running the old build does with every participant: must not throw.
        var oldGroupMedia = new Dictionary<string, int>();
        foreach (var p in shaped.Participants) _ = oldGroupMedia.GetValueOrDefault(p.Nik!);
        Assert.Same(room, CallPrivacy.ForViewer(room, a, admin: true));
    }

    /// A user whose name and email do not contain the NIK, so "the NIK is nowhere in the JSON" is a real check.
    private static IPop.Core.Entities.User U(TestDb t, string nik, bool admin = false)
    {
        var u = admin ? t.AddAdmin(nik) : t.AddUser(nik);
        u.Name = admin ? "Ada Admin" : $"Person {Guid.NewGuid():N}"[..14];
        u.Email = $"{Guid.NewGuid():N}@t.co";
        t.Db.SaveChanges();
        return u;
    }

    private static async Task EndedCallAsync(TestDb t, Guid caller, Guid callee)
    {
        var svc = new CallService(t.Verify());
        var id = (await svc.CreateCallAsync(caller, new CreateCallRequest(callee.ToString()), default)).Room!.Id;
        await svc.SignalAsync(callee, new CallSignalRequest(id, "accept"), default);
        await svc.SignalAsync(caller, new CallSignalRequest(id, "end"), default);
    }

    // ---------------------------------------------------------------- host

    private sealed class Host(WebApplication app, HttpClient client, RecordingHub hub) : IAsyncDisposable
    {
        public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        public RecordingHub Hub => hub;

        public static async Task<Host> StartAsync(TestDb t)
        {
            var b = WebApplication.CreateBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            var hub = new RecordingHub();
            b.Services.AddScoped(_ => new IPopDbContext(t.Options));
            b.Services.AddScoped<ICallService>(sp => new CallService(sp.GetRequiredService<IPopDbContext>()));
            b.Services.AddSingleton<IPermissionEvaluator, AllowAll>();
            b.Services.AddSingleton<IHubContext<CallHub>>(hub);
            b.Services.AddSingleton<ILiveKitTokenService, FakeLiveKit>();
            b.Services.AddSingleton<PushQueue>();
            b.Services.AddRateLimiter(o => o.AddFixedWindowLimiter(CallEndpoints.CallRateLimitPolicy, w => { w.PermitLimit = 1000; w.Window = TimeSpan.FromMinutes(1); }));
            b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            b.Services.AddAuthorization();
            var app = b.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();
            app.MapCalls();
            await app.StartAsync();
            return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, hub);
        }

        public Task<HttpResponseMessage> Get(string path, string nik) => Send(HttpMethod.Get, path, nik, null);

        public Task<HttpResponseMessage> Send(HttpMethod method, string path, string nik, object? body)
        {
            var req = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            req.Headers.Add("X-Test-Nik", nik);
            return client.SendAsync(req);
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakeLiveKit : ILiveKitTokenService
    {
        public string GenerateToken(string roomName, string identity, string name, TimeSpan? ttl = null,
            IReadOnlyList<string>? sources = null, bool canUpdateOwnMetadata = false) => $"{roomName}|{identity}";
        public string? PublicUrl => "ws://127.0.0.1:7880";
        public string? ServerUrl => PublicUrl;
        public string? ServerApiUrl => PublicUrl;
        public string GenerateAdminToken(string? room, TimeSpan? ttl = null, bool record = false) => "admin";
        public bool IsConfigured => true;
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
