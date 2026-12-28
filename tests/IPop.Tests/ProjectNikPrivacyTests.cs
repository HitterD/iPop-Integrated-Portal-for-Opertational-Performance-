using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Application.Rbac;
using IPop.Application.Realtime;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Item 229 step B: NIK and position are admin-only. The real Projects endpoint map runs on a loopback host
/// (same seam as ChatPeopleEndpointTests) and the wire JSON is checked: an ordinary member gets no one
/// else's NIK or job title from any Projects read, only their own NIK; an admin still gets every NIK;
/// people are keyed by user id; legacy NIK inputs keep working.
public class ProjectNikPrivacyTests
{
    private const string OwnerNik = "SECRET-OWN-1";
    private const string MemberNik = "SECRET-MEM-2";
    private const string AdminNik = "SECRET-ADM-3";
    private const string OutsiderNik = "SECRET-OUT-4";
    private const string Title = "Secret Plant Manager";

    private sealed record World(Guid ProjectId, Guid TaskId, User Owner, User Member, User Admin, User Outsider);

    private static async Task<World> SeedAsync(TestDb t)
    {
        var owner = t.AddUser(OwnerNik);
        var member = t.AddUser(MemberNik);
        var admin = t.AddAdmin(AdminNik);
        var outsider = t.AddUser(OutsiderNik);
        // TestDb names and mails people after their NIK; give them plain ones so a NIK in the JSON is a real leak.
        var names = new[] { (owner, "Olivia Owner"), (member, "Mira Member"), (admin, "Adam Admin"), (outsider, "Outside Person") };
        foreach (var (u, name) in names)
        {
            u.Name = name; u.Email = name.Replace(' ', '.').ToLowerInvariant() + "@ipop.test"; u.Position = Title;
        }
        t.Db.SaveChanges();

        var svc = new ProjectService(t.Db);
        var p = (await svc.CreateProjectAsync(owner.Id, new CreateProjectRequest("Privacy", null, 2026, Guid.Empty,
            DateTime.UtcNow.Date, DateTime.UtcNow.Date.AddDays(30), null, null), default)).Project!;
        Assert.True((await svc.AddMemberAsync(owner.Id, p.Id, new AddProjectMemberRequest(member.Id, "member"), default)).Success);
        Assert.True((await svc.AddMemberAsync(owner.Id, p.Id, new AddProjectMemberRequest(admin.Id, "member"), default)).Success);
        var task = (await svc.CreateTaskAsync(owner.Id, new CreateTaskRequest(p.Id, null, "Late task", null, "todo", null,
            DateTime.UtcNow.Date.AddDays(-5), DateTime.UtcNow.Date.AddDays(-1), 8, null, null), default)).Task!;
        Assert.True((await svc.AssignUserAsync(owner.Id, task.Id, owner.Id, null, default)).Success);
        Assert.True((await svc.AssignUserAsync(owner.Id, task.Id, member.Id, null, default)).Success);
        t.Db.ProjectTaskComments.Add(new ProjectTaskComment
        {
            Id = Guid.NewGuid(), TaskId = task.Id, AuthorId = owner.Id, Content = "owner says hi", CreatedAt = DateTime.UtcNow,
        });
        t.Db.SaveChanges();
        Assert.True((await new ProjectTimeService(t.Db).AddManualAsync(owner.Id, task.Id,
            new AddTimeEntryRequest(30, DateTime.UtcNow.AddHours(-2), null), default)).Success);
        return new World(p.Id, task.Id, owner, member, admin, outsider);
    }

    private static string[] Reads(World w) =>
    [
        $"/api/projects/{w.ProjectId}",
        $"/api/projects/{w.ProjectId}/members",
        $"/api/projects/{w.ProjectId}/people?q=outside",
        $"/api/projects/{w.ProjectId}/tasks/list?page=1&pageSize=50",
        $"/api/projects/{w.ProjectId}/kanban",
        $"/api/projects/tasks/{w.TaskId}",
        $"/api/projects/{w.ProjectId}/workload",
        $"/api/projects/{w.ProjectId}/workload/weekly",
        $"/api/projects/{w.ProjectId}/gantt/v2",
        $"/api/projects/{w.ProjectId}/overview",
        $"/api/projects/{w.ProjectId}/milestones",
        $"/api/projects/{w.ProjectId}/activity",
        $"/api/projects/tasks/{w.TaskId}/comments",
        $"/api/projects/tasks/{w.TaskId}/time",
        $"/api/projects/{w.ProjectId}/timesheet?weekStart={DateTime.UtcNow.Date.AddDays(-(int)DateTime.UtcNow.DayOfWeek):yyyy-MM-dd}",
        "/api/projects/my-work",
        "/api/projects/portfolio",
        "/api/projects/portfolio/tasks?filter=workload",
        "/api/projects/portfolio/tasks?filter=overdue",
        "/api/projects?page=1&pageSize=20",
    ];

    [Fact]
    public async Task An_ordinary_member_gets_no_other_nik_or_position_from_any_projects_read()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        var (app, c) = await StartAsync(t);
        try
        {
            foreach (var url in Reads(w))
            {
                var body = await Ok(c, url, MemberNik);
                Assert.DoesNotContain(OwnerNik, body);
                Assert.DoesNotContain(AdminNik, body);
                Assert.DoesNotContain(OutsiderNik, body);
                Assert.DoesNotContain(Title, body);
            }
            // The member's own NIK is still theirs to see; people are keyed by user id.
            var members = await Ok(c, $"/api/projects/{w.ProjectId}/members", MemberNik);
            Assert.Contains(MemberNik, members);
            Assert.Contains(w.Owner.Id.ToString(), members);
            var people = await Ok(c, $"/api/projects/{w.ProjectId}/people?q=outside", MemberNik);
            Assert.Contains(w.Outsider.Id.ToString(), people);
            Assert.Contains(w.Outsider.Email, people);
            var comments = await Ok(c, $"/api/projects/tasks/{w.TaskId}/comments", MemberNik);
            Assert.Contains(w.Owner.Id.ToString(), comments);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task An_admin_still_gets_every_nik()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        var (app, c) = await StartAsync(t);
        try
        {
            Assert.Contains(OwnerNik, await Ok(c, $"/api/projects/{w.ProjectId}/members", AdminNik));
            Assert.Contains(MemberNik, await Ok(c, $"/api/projects/{w.ProjectId}/tasks/list?page=1&pageSize=50", AdminNik));
            Assert.Contains(OwnerNik, await Ok(c, $"/api/projects/tasks/{w.TaskId}/comments", AdminNik));
            Assert.Contains(OutsiderNik, await Ok(c, $"/api/projects/{w.ProjectId}/people?q=outside", AdminNik));
            Assert.Contains(OwnerNik, await Ok(c, $"/api/projects/{w.ProjectId}/workload", AdminNik));
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Meeting_invitees_are_user_ids_without_any_nik_and_members_only()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        var (app, c) = await StartAsync(t);
        try
        {
            // A plain member (not admin) asks: the ids come back, no NIK of anyone, 404 for a non-member.
            var allBody = await Ok(c, $"/api/projects/{w.ProjectId}/meeting-invitees", MemberNik);
            var all = JsonSerializer.Deserialize<Guid[]>(allBody)!;
            Assert.Equal([w.Owner.Id, w.Member.Id, w.Admin.Id], all);
            var assigneesBody = await Ok(c, $"/api/projects/{w.ProjectId}/meeting-invitees?taskId={w.TaskId}", MemberNik);
            var assignees = JsonSerializer.Deserialize<Guid[]>(assigneesBody)!;
            Assert.Equal([w.Owner.Id, w.Member.Id], assignees);
            foreach (var nik in new[] { OwnerNik, MemberNik, AdminNik, OutsiderNik })
            {
                Assert.DoesNotContain(nik, allBody);
                Assert.DoesNotContain(nik, assigneesBody);
            }
            Assert.Equal(HttpStatusCode.NotFound, (await Get(c, $"/api/projects/{w.ProjectId}/meeting-invitees", OutsiderNik)).StatusCode);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Legacy_nik_inputs_still_work_and_the_user_id_wins()
    {
        using var t = new TestDb();
        var w = await SeedAsync(t);
        var svc = new ProjectService(t.Db);
        var other = t.AddUser("LEGACY-5");

        // Old clients: owner by NIK (OwnerId empty), member by NIK (UserId empty).
        var byNik = await svc.CreateProjectAsync(w.Member.Id, new CreateProjectRequest("Legacy", null, 2026, Guid.Empty,
            null, null, null, null, OwnerNik: OwnerNik), default);
        Assert.Equal(w.Owner.Id, byNik.Project!.OwnerId);
        Assert.True((await svc.AddMemberAsync(w.Owner.Id, w.ProjectId, new AddProjectMemberRequest(Guid.Empty, "member", other.Nik), default)).Success);
        Assert.Contains(await svc.GetMembersAsync(w.ProjectId, default), m => m.UserId == other.Id);

        // New clients: the user id; it wins over a NIK sent next to it.
        var byId = await svc.CreateProjectAsync(w.Member.Id, new CreateProjectRequest("ById", null, 2026, w.Admin.Id,
            null, null, null, null, OwnerNik: OwnerNik), default);
        Assert.Equal(w.Admin.Id, byId.Project!.OwnerId);
        var moved = await svc.UpdateProjectAsync(w.Admin.Id, byId.Project.Id, new UpdateProjectRequest(null, null, null, w.Member.Id,
            null, null, null, null, null, OwnerNik: OwnerNik), default);
        Assert.Equal(w.Member.Id, moved.Project!.OwnerId);
    }

    [Fact]
    public void Mask_clears_nik_fields_and_text_positions_but_keeps_own_nik_and_sort_positions()
    {
        var node = JsonNode.Parse("""
            {"ownerNik":"A1","nik":"ME","items":[{"authorNik":"B2","position":3},{"position":"Boss","assigneeNiks":["ME","C3"]}],
             "name":"A1 is not a field"}
            """);
        Assert.True(ProjectNikPrivacy.Mask(node, "me"));
        Assert.Null(node!["ownerNik"]);
        Assert.Equal("ME", (string?)node["nik"]);
        Assert.Null(node["items"]![0]!["authorNik"]);
        Assert.Equal(3, (int)node["items"]![0]!["position"]!);
        Assert.Null(node["items"]![1]!["position"]);
        Assert.Equal(["ME"], node["items"]![1]!["assigneeNiks"]!.AsArray().Select(x => (string?)x));
        Assert.False(ProjectNikPrivacy.Mask(JsonNode.Parse("""["A1","B2"]"""), null));
    }

    // ── host ──

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(TestDb t)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var s = b.Services;
        s.AddScoped(_ => new IPopDbContext(t.Options));
        s.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        s.AddAuthorization();
        s.AddSingleton<IPermissionEvaluator, AllowAll>();
        s.AddSingleton<IRealtime, HubWorld.Realtime>();
        s.AddSingleton<INotificationGatewayService, HubWorld.Gateway>();
        s.AddSingleton<IChatNotifier>(_ => throw new NotSupportedException("not used by reads"));
        s.AddScoped<ITaskFileService>(_ => throw new NotSupportedException("not used by reads"));
        s.AddScoped<IProjectService, ProjectService>();
        s.AddScoped<IProjectFieldService, ProjectFieldService>();
        s.AddScoped<IProjectStatusService, ProjectStatusService>();
        s.AddScoped<IProjectStatusSetService, ProjectStatusSetService>();
        s.AddScoped<IPortfolioService, PortfolioService>();
        s.AddScoped<IMyWorkService, MyWorkService>();
        s.AddScoped<IProjectFormService, ProjectFormService>();
        s.AddScoped<IProjectCloseService, ProjectCloseService>();
        s.AddScoped<IProjectAutomationService, ProjectAutomationService>();
        s.AddScoped<IProjectOverviewService, ProjectOverviewService>();
        s.AddScoped<IGanttService, GanttService>();
        s.AddScoped<IMilestoneService, MilestoneService>();
        s.AddScoped<IProjectTemplateService, ProjectTemplateService>();
        s.AddScoped<IProjectTimeService, ProjectTimeService>();
        var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapProjectPortfolio();
        app.MapProjects();
        app.MapProjectTime();
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> Get(HttpClient c, string path, string nik)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("X-Test-Nik", nik);
        return c.SendAsync(req);
    }

    private static async Task<string> Ok(HttpClient c, string path, string nik)
    {
        var r = await Get(c, path, nik);
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{path} → {(int)r.StatusCode}: {body}");
        return body;
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) =>
            Task.FromResult(true);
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

/// ProjectNikPrivacy masks by JSON property name, so every Projects DTO must name its NIK fields so the filter
/// sees them: a string (or string list) whose name mentions "nik" must end in Nik/Niks, a text job title must be
/// called Position, and no DTO may carry a Dictionary keyed by string (keys are never masked). Exceptions are
/// listed explicitly. GET /meeting-invitees returns a bare Guid[] (user ids for Calendar's Schedule meeting),
/// so it has no DTO here.
public class ProjectDtoNikShapeTests
{
    /// Type.Property → why it is allowed.
    private static readonly Dictionary<string, string> Allowed = new()
    {
        // Request only (client → server): role key → user ids, no NIK.
        ["CreateProjectFromTemplateRequest.RoleAssignments"] = "request, values are user ids",
        // Request only: intake form answers keyed by question key, typed by the submitter.
        ["SubmitFormRequest.Answers"] = "request, question key → answer",
    };

    private static IEnumerable<Type> Dtos() =>
        typeof(ProjectDto).Assembly.GetTypes().Where(t => t.Namespace == "IPop.Application.Projects" && t.IsPublic && !t.IsInterface)
            .Concat(typeof(ProjectEndpoints).GetNestedTypes().Where(t => t.IsNestedPublic))
            .Concat(typeof(PortfolioEndpoints).GetNestedTypes().Where(t => t.IsNestedPublic));

    private static bool IsText(Type t) => t == typeof(string)
        || (t != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(t)
            && t.IsGenericType && t.GetGenericArguments() is [var a] && a == typeof(string))
        || t == typeof(string[]);

    [Fact]
    public void Every_projects_dto_names_nik_and_position_fields_so_the_filter_masks_them()
    {
        var bad = new List<string>();
        foreach (var t in Dtos())
            foreach (var p in t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                var id = $"{t.Name}.{p.Name}";
                if (Allowed.ContainsKey(id)) continue;
                var pt = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                if (p.Name.Contains("nik", StringComparison.OrdinalIgnoreCase) && IsText(pt)
                    && !p.Name.EndsWith("Nik", StringComparison.Ordinal) && !p.Name.EndsWith("Niks", StringComparison.Ordinal))
                    bad.Add($"{id}: NIK field not ending in Nik/Niks");
                if (p.Name.Contains("position", StringComparison.OrdinalIgnoreCase) && pt == typeof(string) && p.Name != "Position")
                    bad.Add($"{id}: text position not named Position");
                if (pt.IsGenericType && pt.GetGenericArguments() is [var k, _] && k == typeof(string)
                    && pt.GetInterfaces().Concat([pt]).Any(i => i.IsGenericType && i.GetGenericTypeDefinition() is var d
                        && (d == typeof(IDictionary<,>) || d == typeof(IReadOnlyDictionary<,>))))
                    bad.Add($"{id}: string-keyed dictionary (keys are not masked)");
            }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    [Fact]
    public void The_scan_sees_the_dtos_it_guards() =>
        Assert.Contains(Dtos(), t => t == typeof(ProjectMemberDto) || t == typeof(ProjectEndpoints.TaskCommentDto));
}
