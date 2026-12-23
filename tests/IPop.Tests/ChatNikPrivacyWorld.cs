using System.Net;
using System.Net.Http.Json;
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

namespace IPop.Tests;

/// Item 237 B3: the REAL /api/chat endpoints, the REAL ChatService and the REAL ChatNikFilter on a loopback host over SQLite, with a company where every
/// person has a NIK that is easy to find in a JSON body. The viewer is an ordinary user (Me), an admin (Adm) or somebody else, by header.
internal sealed class ChatNikPrivacyWorld : IDisposable
{
    public const string MeNik = "ME-P", RaNik = "RA-P-7741", BuNik = "BU-P-8852", AdmNik = "ADM-P-1", GoneNik = "GONE-P-9";
    /// Every NIK of somebody who is NOT the ordinary viewer.
    public static readonly string[] Others = [RaNik, BuNik, AdmNik, GoneNik];

    public readonly TestDb T = new();
    public readonly User Me, Ra, Bu, Adm, Gone;
    public readonly ChatRoom Dm, Group;
    public readonly ChatMessage Hello, Mention, Thread, ThreadReply, LegacyPoll, ForwardedPoll, WithPhoto;
    public readonly bool HideNik;
    /// Every per-user realtime event the endpoints sent (nik, event name), for tests that need to know who was told.
    public readonly System.Collections.Concurrent.ConcurrentQueue<(string Nik, string Evt)> UserEvents = new();

    public ChatNikPrivacyWorld(bool hideNik = true)
    {
        HideNik = hideNik;
        Me = U(MeNik, "Maya Me"); Ra = U(RaNik, "Rina Real"); Bu = U(BuNik, "Budi Real"); Adm = U(AdmNik, "Ari Admin"); Gone = U(GoneNik, "Gita Gone");
        Dm = T.AddRoom("dm"); T.AddMember(Dm.Id, Me.Id); T.AddMember(Dm.Id, Ra.Id);
        T.AddMessage(Dm.Id, Ra.Id, "hi from Rina");
        Group = T.AddRoom("group", "Line 2");
        T.AddMember(Group.Id, Me.Id, "owner"); T.AddMember(Group.Id, Ra.Id); T.AddMember(Group.Id, Bu.Id); T.AddMember(Group.Id, Adm.Id);
        T.AddMember(Group.Id, Gone.Id, leftAt: DateTime.UtcNow.AddDays(-1));
        Hello = T.AddMessage(Group.Id, Ra.Id, "hello team");
        Mention = T.AddMessage(Group.Id, Bu.Id, $"look @[Maya Me](u:{Me.Id:D}) and @[Rina Real](u:{Ra.Id:D})");
        T.Db.ChatMentions.AddRange(
            new ChatMention { Id = Guid.NewGuid(), MessageId = Mention.Id, UserId = Me.Id, CreatedAt = DateTime.UtcNow },
            new ChatMention { Id = Guid.NewGuid(), MessageId = Mention.Id, UserId = Ra.Id, CreatedAt = DateTime.UtcNow });
        Thread = T.AddMessage(Group.Id, Ra.Id, "thread starter");
        ThreadReply = T.AddMessage(Group.Id, Bu.Id, "thread reply");
        ThreadReply.ThreadParentId = Thread.Id; Thread.ThreadReplyCount = 1; Thread.LastThreadReplyAt = ThreadReply.CreatedAt;
        // Rows written before item 237 keep NIK voters: one drawn as a card, one forwarded by the legacy "[forwarded]" prefix (raw text on screen).
        var votes = """{"Question":"Lunch?","Options":["Rice","Noodles"],"AllowMultiple":false,"Votes":{"0":["RANIK","BUNIK","MENIK"],"1":["ADMNIK","GONENIK"]}}"""
            .Replace("RANIK", RaNik).Replace("BUNIK", BuNik).Replace("MENIK", MeNik).Replace("ADMNIK", AdmNik).Replace("GONENIK", GoneNik);
        LegacyPoll = T.AddMessage(Group.Id, Ra.Id, "[poll]" + votes);
        ForwardedPoll = T.AddMessage(Group.Id, Bu.Id, "[forwarded] [poll]" + votes);
        WithPhoto = T.AddMessage(Group.Id, Ra.Id, "photo of the belt");
        T.Db.ChatAttachments.Add(new ChatAttachment { Id = Guid.NewGuid(), MessageId = WithPhoto.Id, FileName = "belt.png", FileSize = 10, MimeType = "image/png", SynologyServer = "local", SynologyPath = "chat-files/x.png", Width = 4, Height = 4, CreatedAt = DateTime.UtcNow });
        T.Db.ChatPinnedMessages.Add(new ChatPinnedMessage { Id = Guid.NewGuid(), RoomId = Group.Id, MessageId = Hello.Id, PinnedByUserId = Ra.Id, PinnedAt = DateTime.UtcNow });
        T.Db.SaveChanges();
    }

    private User U(string nik, string name) { var u = T.AddUser(nik); u.Name = name; u.Email = $"{name.Split(' ')[0].ToLower()}@t.co"; T.Db.SaveChanges(); return u; }

    public void Dispose() => T.Dispose();

    public async Task<(WebApplication App, HttpClient Client)> StartAsync(Action<WebApplication>? mapMore = null, Action<WebApplicationBuilder>? configure = null)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        b.Services.AddScoped(_ => new IPopDbContext(T.Options));
        b.Services.AddMemoryCache();
        b.Services.AddScoped<ICalendarLeaveService, CalendarLeaveLookup>();
        b.Services.AddScoped<IChatService>(sp => new ChatService(sp.GetRequiredService<IPopDbContext>(), null, sp.GetRequiredService<ICalendarLeaveService>()));
        b.Services.AddSingleton<IPermissionEvaluator>(new AllowAll());
        b.Services.AddSingleton<IChatNotifier>(new NoopNotifier());
        b.Services.AddSingleton<IRealtime>(new NoopRealtime(UserEvents));
        foreach (var t in new[] { typeof(Microsoft.AspNetCore.SignalR.IHubContext<IPop.Api.Notes.NotesHub>), typeof(IPop.Application.Notes.INoteService),
            typeof(IPop.Application.Files.IFileAccessService), typeof(INotificationGateway) })
            b.Services.AddSingleton(t, typeof(DispatchProxy).GetMethod("Create", 2, Type.EmptyTypes)!.MakeGenericMethod(t, typeof(Unused)).Invoke(null, null)!);
        b.Services.Configure<ChatPrivacyOptions>(o => o.HideNik = HideNik);
        b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        b.Services.AddAuthorization();
        configure?.Invoke(b);
        var app = b.Build();
        // One request at a time: TestDb is one SQLite connection.
        var gate = new SemaphoreSlim(1, 1);
        app.Use(async (ctx, next) => { await gate.WaitAsync(); try { await next(ctx); } finally { gate.Release(); } });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapChat();
        mapMore?.Invoke(app);
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    public static HttpRequestMessage Req(HttpMethod m, string path, string nik, bool admin = false, object? body = null)
    {
        var r = new HttpRequestMessage(m, path);
        r.Headers.Add("X-Test-Nik", nik);
        if (admin) r.Headers.Add("X-Test-Admin", "1");
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class NoopRealtime(System.Collections.Concurrent.ConcurrentQueue<(string Nik, string Evt)> sent) : IRealtime
    {
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) { sent.Enqueue((nik, evt)); return Task.CompletedTask; }
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopNotifier : IChatNotifier
    {
        public Task NotifyNewMessageAsync(Guid roomId, MessageDto message, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyMessageEditedAsync(Guid roomId, MessageDto message, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyMessageDeletedAsync(Guid roomId, Guid messageId, string replacement, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyReactionAsync(Guid roomId, Guid messageId, ReactionDto reaction, CancellationToken ct) => Task.CompletedTask;
        public Task NotifySeenUpdateAsync(Guid roomId, Guid messageId, SeenByDto reader, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyTypingAsync(Guid roomId, Guid userId, string userNik, string displayName, bool isTyping, string? excludingConnectionId, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyMemberChangeAsync(Guid roomId, MemberChangeDto change, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyPinnedChangeAsync(Guid roomId, PinnedChangeDto change, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyDeliveryAsync(Guid userId, Guid messageId, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyRemovedAsync(Guid removedUserId, Guid roomId, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyAddedAsync(IEnumerable<Guid> userIds, Guid roomId, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyRoomUpdatedAsync(Guid roomId, RoomUpdateDto update, CancellationToken ct) => Task.CompletedTask;
        public Task NotifyThreadReplyAsync(Guid roomId, MessageDto reply, CancellationToken ct) => Task.CompletedTask;
    }

    private class Unused : DispatchProxy { protected override object? Invoke(MethodInfo? m, object?[]? a) => null; }

    /// Header sign-in; "sub" is the user id (as a real token has), the Admin role only when X-Test-Admin is sent.
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, IServiceScopeFactory scopes) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Nik", out var nik)) return Task.FromResult(AuthenticateResult.NoResult());
            using var scope = scopes.CreateScope();
            var id = scope.ServiceProvider.GetRequiredService<IPopDbContext>().Users.Where(u => u.Nik == nik.ToString()).Select(u => (Guid?)u.Id).FirstOrDefault();
            var claims = new List<Claim> { new("nik", nik.ToString()), new(ClaimTypes.Name, nik.ToString()) };
            if (id is { } g) claims.Add(new Claim("sub", g.ToString()));
            if (Request.Headers.ContainsKey("X-Test-Admin")) claims.Add(new Claim(ClaimTypes.Role, "Admin"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
        }
    }
}
