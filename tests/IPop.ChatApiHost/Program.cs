using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using IPop.Api.Chat;
using IPop.Api.Endpoints;
using IPop.Api.Presence;
using IPop.Api.Realtime;
using IPop.Application.Chat;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Calendar;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

// Usage: dotnet IPop.ChatApiHost.dll [http://127.0.0.1:5295]
// Sign in by sending "Authorization: Bearer test.<NIK>" (SignalR sends it as ?access_token=). ADM-1 is an Admin; every other NIK is an ordinary user.
// GET /__test/users lists the seeded people with their ids (a test-only endpoint). Only the loopback is ever listened on.
var url = args.FirstOrDefault() ?? "http://127.0.0.1:5295";
// Everything here is allow-all (permissions, CORS, "Bearer test.<NIK>" sign-in): it must never listen beyond this machine.
if (!Uri.TryCreate(url, UriKind.Absolute, out var listen) || !(listen.IsLoopback))
{
    Console.Error.WriteLine($"IPop.ChatApiHost listens on a loopback address only (127.0.0.1, localhost or ::1); got '{url}'.");
    return 2;
}
var b = WebApplication.CreateBuilder();
b.WebHost.UseUrls(url);
b.Logging.ClearProviders();

// A file database in WAL mode: several browsers write at once, and shared-cache in-memory SQLite answers "table is locked" instead of waiting.
var dbFile = Path.Combine(Path.GetTempPath(), $"ipop-chatapihost-{Environment.ProcessId}.db");
foreach (var f in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" }) if (File.Exists(f)) File.Delete(f);
var cs = $"Data Source={dbFile};Default Timeout=15;Pooling=true";
var options = new DbContextOptionsBuilder<IPopDbContext>().UseSqlite(cs).Options;
var contentRoot = b.Environment.ContentRootPath;
using (var db = new IPopDbContext(options))
{
    db.Database.EnsureCreated();
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    Seed(db, contentRoot);
}

b.Services.AddScoped(_ => new IPopDbContext(options));
b.Services.AddMemoryCache();
b.Services.AddScoped<ICalendarLeaveService, CalendarLeaveLookup>();
b.Services.AddScoped<IChatService>(sp => new ChatService(sp.GetRequiredService<IPopDbContext>(), null, sp.GetRequiredService<ICalendarLeaveService>()));
b.Services.AddScoped<IChatNotifier, ChatNotifier>();
b.Services.AddSingleton<IPermissionEvaluator>(new AllowAll());
b.Services.AddSignalR();
b.Services.Configure<IPop.Application.Chat.ChatPrivacyOptions>(b.Configuration.GetSection("Chat"));   // Chat__HideNik=false = the server as it was before step B3
b.Services.AddSingleton<IRealtime, HubRealtime>();
b.Services.AddSingleton<PresenceBroadcaster>();
b.Services.AddSingleton<PresenceConnections>();
b.Services.AddSingleton<PresenceDevices>();
foreach (var t in new[] { typeof(Microsoft.AspNetCore.SignalR.IHubContext<IPop.Api.Notes.NotesHub>), typeof(IPop.Application.Notes.INoteService),
    typeof(IPop.Application.Files.IFileAccessService), typeof(INotificationGateway) })
    b.Services.AddSingleton(t, typeof(DispatchProxy).GetMethod("Create", 2, Type.EmptyTypes)!.MakeGenericMethod(t, typeof(Unused)).Invoke(null, null)!);
b.Services.AddSingleton(DispatchProxy.Create<Microsoft.AspNetCore.SignalR.IHubContext<IPop.Api.Notifications.NotificationHub>, Unused>());
b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
b.Services.AddAuthorization();
b.Services.AddCors(o => o.AddDefaultPolicy(p => p.SetIsOriginAllowed(_ => true).AllowAnyHeader().AllowAnyMethod().AllowCredentials().WithExposedHeaders("Retry-After", "X-Hub-Note")));

var app = b.Build();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapChat();
app.MapPresence();
app.MapHub<ChatHub>("/hubs/chat").RequireAuthorization();
app.MapHub<AppHub>("/hubs/app").RequireAuthorization();

// Test-only conveniences. The photo endpoints belong to the Directory/Profile module (out of scope here): they answer from the same database.
app.MapGet("/__test/users", async (IPopDbContext db) => Results.Ok(await db.Users.AsNoTracking()
    .Select(u => new { id = u.Id, nik = u.Nik, name = u.Name, email = u.Email, photoId = u.PhotoPath }).ToListAsync()));
app.MapGet("/__test/seed", () => Results.Ok(SeedInfo.Current));
app.MapGet("/api/photos", async (string? by, IPopDbContext db) =>
{
    var rows = await db.Users.AsNoTracking().Where(u => u.PhotoPath != null).Select(u => new { u.Id, u.Nik, u.PhotoPath }).ToListAsync();
    return Results.Ok(by == "id" ? rows.ToDictionary(r => r.Id.ToString(), r => r.PhotoPath!) : rows.SelectMany(r => new[] { (r.Id.ToString(), r.PhotoPath!), (r.Nik, r.PhotoPath!) }).ToDictionary());
});
app.MapGet("/api/photos/{photoId}/{size?}", (string photoId, string? size) => Results.File(Pix.Png, "image/png"));
await app.StartAsync();
Console.WriteLine($"READY {app.Urls.First()}");
await app.WaitForShutdownAsync();
return 0;


static Guid IdOf(string nik) => new(MD5.HashData(Encoding.UTF8.GetBytes("chatapihost:" + nik)));

static void Seed(IPopDbContext db, string contentRoot)
{
    var depts = new Dictionary<string, Department>();
    User Add(string nik, string name, string email, string dept, string? photo = null)
    {
        if (!depts.TryGetValue(dept, out var d)) { d = new Department { Id = Guid.NewGuid(), Code = dept, Name = dept, IsActive = true }; db.Departments.Add(d); depts[dept] = d; }
        var u = new User { Id = IdOf(nik), Nik = nik, Name = name, Email = email, DepartmentId = d.Id, PhotoPath = photo, MustChangePassword = false, IsActive = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, Position = nik == "ADM-1" ? "IT Manager" : "Operator" };
        db.Users.Add(u);
        return u;
    }
    var me = Add("ME-1", "Demo User", "demo@ipop.test", "ICT");
    var admin = Add("ADM-1", "Site Admin", "admin@ipop.test", "ICT");
    var ratna = Add("19-0100", "Ratna Wulandari", "ratna@ipop.test", "ICT", "photo-ratna");
    var budi = Add("19-0500", "Budi Santoso", "budi@ipop.test", "ICT");
    var budi2 = Add("19-0600", "Budi Santoso", "budi.s@ipop.test", "HR");      // a twin name: told apart by id (and email), never by NIK
    var eka = Add("19-0501", "Eka Prasetyo", "eka@ipop.test", "Finance");
    var lone = Add("19-0700", "Lani Newcomer", "lani@ipop.test", "HR");         // nobody has a DM with her: she shows in New chat
    db.SaveChanges();
    db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = "Admin" });
    db.SaveChanges();
    db.UserRoles.Add(new UserRole { UserId = admin.Id, RoleId = db.Roles.Single(r => r.Name == "Admin").Id });

    var now = DateTime.UtcNow;
    ChatRoom Room(string type, string? name) { var r = new ChatRoom { Id = Guid.NewGuid(), Type = type, Name = name, IsActive = true, CreatedAt = now.AddHours(-3), LastMessageAt = now }; db.ChatRooms.Add(r); return r; }
    void Member(ChatRoom r, User u, string role = "member") => db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = r.Id, UserId = u.Id, Role = role, JoinedAt = now.AddHours(-3) });
    ChatMessage Msg(ChatRoom r, User from, string text, int minutesAgo, Guid? parent = null, string type = "text")
    {
        var m = new ChatMessage { Id = Guid.NewGuid(), RoomId = r.Id, SenderId = from.Id, Type = type, Content = text, IdempotencyKey = Guid.NewGuid(), CreatedAt = now.AddMinutes(-minutesAgo), ThreadParentId = parent };
        db.ChatMessages.Add(m);
        return m;
    }

    var dm = Room("dm", null); Member(dm, me); Member(dm, ratna);
    Msg(dm, ratna, "Morning! Did the line 2 report go out?", 50);
    Msg(dm, me, "Yes, sent at 8.", 48);

    var admDm = Room("dm", null); Member(admDm, admin); Member(admDm, budi);
    Msg(admDm, budi, "Boss, the report is attached to the group.", 45);

    var grp = Room("group", "Line 2 Daily");
    Member(grp, me, "owner"); Member(grp, admin); Member(grp, ratna); Member(grp, budi); Member(grp, eka); Member(grp, budi2);
    var report = Msg(grp, ratna, "Line 2 report is ready.", 40);
    var reply = Msg(grp, budi, "Thanks, checking the belt now.", 38, report.Id);
    report.ThreadReplyCount = 1; report.LastThreadReplyAt = reply.CreatedAt;
    var ping = Msg(grp, eka, $"@[Demo User](u:{me.Id:D}) please look at the numbers", 30);
    db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = ping.Id, UserId = me.Id, IsAllMention = false, CreatedAt = ping.CreatedAt });
    var photoMsg = Msg(grp, ratna, "Photo of the belt", 20);
    var files = Path.Combine(contentRoot, "chat-files"); Directory.CreateDirectory(files);
    File.WriteAllBytes(Path.Combine(files, "belt.png"), Pix.Png);
    db.ChatAttachments.Add(new ChatAttachment { Id = Guid.NewGuid(), MessageId = photoMsg.Id, FileName = "belt.png", FileSize = Pix.Png.Length, MimeType = "image/png", SynologyServer = "local",
        SynologyPath = "chat-files/belt.png", ThumbnailPath = "chat-files/belt.png", Width = 4, Height = 4, CreatedAt = now });
    Msg(grp, budi2, "Second Budi here (HR).", 10);
    // Rows written before item 237: the voters are NIKs in the stored text (one drawn as a card, one forwarded by the legacy "[forwarded]" prefix = raw text).
    var votes = """{"Question":"Lunch?","Options":["Rice","Noodles"],"AllowMultiple":false,"Votes":{"0":["19-0100","19-0500","ME-1"],"1":["ADM-1","19-0501"]}}""";
    Msg(grp, ratna, "[poll]" + votes, 8);
    Msg(grp, budi, "[forwarded] [poll]" + votes, 6);
    db.SaveChanges();
    SeedInfo.Current = new SeedInfo(dm.Id, grp.Id, report.Id);
}

static class Pix { public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAFklEQVR4nGP8z8Dwn4EIwESMolGFyAoBEOQBCX2PVp0AAAAASUVORK5CYII="); }

sealed record SeedInfo(Guid DmRoomId, Guid GroupRoomId, Guid ThreadParentId)
{
    public static SeedInfo Current { get; set; } = default!;
}

sealed class AllowAll : IPermissionEvaluator
{
    public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
}

// A stand-in for services the Chat endpoints name but these tests never need. A bool property answers false, so
// IFileAccessService.HasServiceAccount is false and uploads stay in the local chat-files/ folder.
class Unused : DispatchProxy
{
    protected override object? Invoke(MethodInfo? m, object?[]? a)
        => m?.ReturnType is { IsValueType: true } t && t != typeof(void) ? Activator.CreateInstance(t) : null;
}

sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, IServiceScopeFactory scopes) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = Request.Headers.Authorization.ToString() is { Length: > 7 } h && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..] : Request.Query["access_token"].ToString();
        if (!token.StartsWith("test.")) return AuthenticateResult.NoResult();
        var nik = token["test.".Length..];
        using var scope = scopes.CreateScope();
        var user = await scope.ServiceProvider.GetRequiredService<IPopDbContext>().Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik);
        if (user is null) return AuthenticateResult.Fail("unknown test user");
        var claims = new List<Claim> { new("nik", nik), new("sub", user.Id.ToString()), new(ClaimTypes.Name, nik) };
        if (nik == "ADM-1") claims.Add(new Claim(ClaimTypes.Role, "Admin"));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test"));
    }
}
