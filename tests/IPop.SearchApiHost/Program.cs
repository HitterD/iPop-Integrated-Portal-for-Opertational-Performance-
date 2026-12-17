using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using IPop.Api.Endpoints;
using IPop.Application.Dashboard;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Search;
using IPop.Infrastructure.Search.Providers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

// Usage: dotnet IPop.SearchApiHost.dll [http://127.0.0.1:5290]
// Everybody is the ordinary user "ME-1" (send X-Test-Admin: 1 to be an admin). 30 people match "ratna".
var url = args.FirstOrDefault() ?? "http://127.0.0.1:5290";
var b = WebApplication.CreateBuilder();
b.WebHost.UseUrls(url);
b.Logging.ClearProviders();

// Shared-cache in-memory SQLite: every request gets its own connection (several endpoints run at once; one shared connection
// throws when two requests overlap). The sentinel connection keeps the database alive.
const string cs = "Data Source=file:searchapihost?mode=memory&cache=shared";
var sentinel = new SqliteConnection(cs);
sentinel.Open();
var options = new DbContextOptionsBuilder<IPopDbContext>().UseSqlite(cs).Options;
using (var db = new IPopDbContext(options)) { db.Database.EnsureCreated(); Seed(db); }

b.Services.AddScoped(_ => new IPopDbContext(options));
b.Services.AddScoped<ISearchModuleProvider, DirectorySearchProvider>();
b.Services.AddScoped<ISearchModuleProvider>(_ => new Fake("chat", "Chat", "message-circle", 20, "message-circle", "Direct message", 6));
b.Services.AddScoped<ISearchModuleProvider>(_ => new Fake("mail", "Mail", "mail", 30, "mail", "ratna@ipop.co.id", 2));
// Modules with no hits for "ratna": they exist (so Quick actions show New note/event/call/ticket) but get no chip.
foreach (var (k, l, o) in new[] { ("notes", "Notes", 40), ("calendar", "Calendar", 50), ("calls", "Calls", 60), ("tickets", "Tickets", 70) })
    b.Services.AddScoped<ISearchModuleProvider>(_ => new Fake(k, l, "search", o, "search", "", 0));
b.Services.AddScoped<ISearchService, SearchService>();
// MapDashboardAndSearch also maps /api/dashboard; its service is never called here.
b.Services.AddSingleton(DispatchProxy.Create<IDashboardService, Unused>());
b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
b.Services.AddAuthorization();

var app = b.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapDashboardAndSearch();
ChatPeopleEndpoints.Map(app.MapGroup("/api/chat").RequireAuthorization());
ChatUserEndpoints.Map(app.MapGroup("/api/chat").RequireAuthorization());   // /users/directory and /users/{key} (tests/chat-users-no-nik.browser.cjs); /users/search needs Npgsql ILike
await app.StartAsync();
Console.WriteLine($"READY {app.Urls.First()}");
await app.WaitForShutdownAsync();

static void Seed(IPopDbContext db)
{
    var depts = new Dictionary<string, Department>();
    var divs = new Dictionary<string, Division>();
    User Add(string nik, string name, string email, string? dept = null, string? div = null)
    {
        var u = new User { Id = Guid.NewGuid(), Nik = nik, Name = name, Email = email, MustChangePassword = false, IsActive = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        if (dept is not null)
        {
            if (!depts.TryGetValue(dept, out var d)) { d = new Department { Id = Guid.NewGuid(), Code = dept, Name = dept, IsActive = true }; db.Departments.Add(d); depts[dept] = d; }
            u.DepartmentId = d.Id;
        }
        if (div is not null)
        {
            if (!divs.TryGetValue(div, out var v)) { v = new Division { Id = Guid.NewGuid(), Code = "DV-" + div, Name = div }; db.Divisions.Add(v); divs[div] = v; }
            u.DivisionId = v.Id;
        }
        db.Users.Add(u);
        return u;
    }
    var units = new[] { ("ICT", "IT Infrastructure"), ("Finance", "Accounting"), ("Production", "Assembly Line 2"), ("HR", "Recruitment"), ("Finance", "Tax"), ("Purchasing", "Local Sourcing") };
    var names = new[] { "Ratna Wulandari", "Ratna Dewi", "Ratna Dewi", "Ratnasari Putri", "Ayu Ratnawati", "Dewi Ratnasari", "Dian Ratnasari", "Bayu Pratnaya",
        "Hendra Karatna", "Yohana Seratna", "Andi Suratna", "Maya Ratnaningsih", "Tri Ratnawulan", "Sinta Ratnadewi", "Fajar Ratnanto", "Lina Ratnasih",
        "Omar Ratnawan", "Putu Ratna", "Rizky Ratnaputra", "Wulan Ratnasari", "Zahra Ratnaya", "Yusuf Ratnamurti", "Citra Ratnasari", "Bambang Ratnadi",
        "Nadia Ratnaningrum", "Eko Ratnawijaya", "Fitri Ratnaasih", "Gilang Ratnaputra", "Hana Ratnawati" };
    var me = Add("ME-1", "Demo User", "me@ipop.co.id", "ICT");
    var partner = default(User);
    for (var i = 0; i < names.Length; i++)
    {
        var (dept, div) = i is 1 or 2 ? ("Finance", "Accounting") : units[i % units.Length];
        var email = i is 1 or 2 ? $"ratna.dewi{i}@ipop.co.id" : $"user{i:00}@ipop.co.id";
        var u = Add($"19-{100 + i:0000}", names[i], email, dept, div);
        if (i == 0) { partner = u; u.Position = "Asst. Manager 1"; }   // admin-only fact (never in an ordinary user's payload)
    }
    Add("19-0999", "Indah Permatasari", "ratna.indah@ipop.co.id", "HR", "Recruitment").PhotoPath = "0f1e2d3c-4b5a-4968-8776-655443322110";   // matches by email only: 30 people in all
    var admin = Add("ADM-1", "Site Admin", "admin@ipop.co.id", "ICT");
    db.SaveChanges();
    db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = "Admin" });
    db.SaveChanges();
    db.UserRoles.Add(new UserRole { UserId = admin.Id, RoleId = db.Roles.Single(r => r.Name == "Admin").Id });
    // Ratna Wulandari already has a DM with "me": she is a conversation, not a People row in the chat sidebar.
    var room = new ChatRoom { Id = Guid.NewGuid(), Type = "dm", IsActive = true, CreatedAt = DateTime.UtcNow, LastMessageAt = DateTime.UtcNow };
    db.ChatRooms.Add(room);
    db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = room.Id, UserId = me.Id, Role = "member", JoinedAt = DateTime.UtcNow });
    db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = room.Id, UserId = partner!.Id, Role = "member", JoinedAt = DateTime.UtcNow });
    db.SaveChanges();

    // "Frequently contacted" (global search v2): two colleagues whose names do not match "ratna" (the People totals above stay 30/29),
    // one chatted with this week, one called twice; Ratna Wulandari's DM (no messages) fills the list.
    var budi = Add("19-0500", "Budi Santoso", "budi@ipop.co.id", "ICT", "IT Infrastructure");
    var eka = Add("19-0501", "Eka Prasetyo", "eka@ipop.co.id", "Finance", "Tax");
    db.SaveChanges();
    var dm2 = new ChatRoom { Id = Guid.NewGuid(), Type = "dm", IsActive = true, CreatedAt = DateTime.UtcNow, LastMessageAt = DateTime.UtcNow };
    db.ChatRooms.Add(dm2);
    db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = dm2.Id, UserId = me.Id, Role = "member", JoinedAt = DateTime.UtcNow });
    db.ChatRoomMembers.Add(new ChatRoomMember { Id = Guid.NewGuid(), RoomId = dm2.Id, UserId = budi.Id, Role = "member", JoinedAt = DateTime.UtcNow });
    for (var i = 0; i < 4; i++)
        db.ChatMessages.Add(new ChatMessage { Id = Guid.NewGuid(), RoomId = dm2.Id, SenderId = i % 2 == 0 ? me.Id : budi.Id, Type = "text", Content = "hi", IdempotencyKey = Guid.NewGuid(), CreatedAt = DateTime.UtcNow.AddHours(-i) });
    for (var i = 0; i < 2; i++)
    {
        var call = new CallRoom { Id = Guid.NewGuid(), CreatorId = me.Id, Kind = "user", Status = "ended", StartedAt = DateTime.UtcNow.AddDays(-i - 1), EndedAt = DateTime.UtcNow.AddDays(-i - 1).AddMinutes(3) };
        db.CallRooms.Add(call);
        db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = call.Id, UserId = eka.Id, Status = "accepted", JoinedAt = call.StartedAt });
        db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = call.Id, PerformerId = me.Id, Direction = "outgoing", Result = "completed", DurationSeconds = 180, StartedAt = call.StartedAt, EndedAt = call.EndedAt!.Value });
    }
    db.SaveChanges();
}

/// A module that is not under test (Chat, Mail): a fixed handful of hits so "All" shows People above other modules.
sealed class Fake(string key, string label, string icon, int order, string hitIcon, string sub, int count) : ISearchModuleProvider
{
    public SearchModuleInfo Info { get; } = new(key, label, icon, order);
    public Task<bool> CanSearchAsync(Guid userId, CancellationToken ct) => Task.FromResult(true);
    public Task<SearchPage> SearchAsync(SearchQuery q, CancellationToken ct)
    {
        // Mail ids are GUIDs (the preview reads GET /api/mail/{id}, stubbed by the browser test).
        // "zz…" finds nothing anywhere (the no-results screen).
        var all = Enumerable.Range(0, q.Lower.StartsWith("zz") ? 0 : count).Select(i => new SearchHit(key == "mail" ? new Guid(i + 1, 0, 0, new byte[8]).ToString() : $"{key}{i}", key, i == 0 ? "Ratna Wulandari" : $"{label} {i}", sub, null, $"/{key}", hitIcon, null, "contains")).ToList();
        return Task.FromResult(SearchPage.Ready(key, all.Skip(q.Skip).Take(q.PageSize).ToList(), all.Count, q.Page, q.PageSize));
    }
}

sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var nik = Request.Headers.ContainsKey("X-Test-Admin") ? "ADM-1" : "ME-1";
        var claims = new List<Claim> { new("nik", nik), new(ClaimTypes.Name, nik) };
        if (nik == "ADM-1") claims.Add(new Claim(ClaimTypes.Role, "Admin"));   // IsInRole("Admin"): what ChatEndpoints.CanSeePositions reads
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
    }
}

class Unused : DispatchProxy { protected override object? Invoke(MethodInfo? m, object?[]? a) => null; }
