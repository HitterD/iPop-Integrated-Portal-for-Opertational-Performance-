using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPop.Tests;

/// Theme A2 over the real Projects endpoint map (loopback host, same seam as ProjectNikPrivacyTests): who may read,
/// save, change, delete and apply status sets, and that New project (blank) takes a StatusSetId. The status codes
/// are the contract the UI leans on: 403 not yours / built-in, 404 not visible, 422 invalid.
public class ProjectStatusSetEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static object Body(string name, params (string Label, string Color, string Stage)[] rows) =>
        new { name, statuses = rows.Select(r => new { label = r.Label, color = r.Color, stage = r.Stage }) };

    private static readonly (string, string, string)[] Ok3 = [("Open", "#c4c4c4", "todo"), ("Busy", "#fdab3d", "doing"), ("Closed", "#00c875", "done")];

    private sealed class Host : IAsyncDisposable
    {
        public required TestDb T; public required WebApplication App; public required HttpClient Client;
        public required User Ratna, Dewi, Budi;   // ICT, ICT, HC
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.DisposeAsync(); T.Dispose(); }

        public Task<HttpResponseMessage> Send(User u, HttpMethod m, string path, object? body = null)
        {
            var req = new HttpRequestMessage(m, path);
            req.Headers.Add("X-Test-Nik", u.Nik);
            if (body is not null) req.Content = JsonContent.Create(body);
            return Client.SendAsync(req);
        }
        public async Task<T> Json<T>(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<T>(Web))!;
        public async Task<string> Code(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<Host> StartAsync()
    {
        var t = new TestDb();
        var ict = new Department { Id = Guid.NewGuid(), Code = "ICT", Name = "ICT" };
        var hc = new Department { Id = Guid.NewGuid(), Code = "HC", Name = "Human Capital" };
        t.Db.Departments.AddRange(ict, hc);
        t.Db.SaveChanges();
        User P(string nik, Department d) { var u = t.AddUser(nik); u.DepartmentId = d.Id; t.Db.SaveChanges(); return u; }
        var ratna = P("R1", ict); var dewi = P("D2", ict); var budi = P("B3", hc);
        await ProjectStatusSetService.EnsureSeededAsync(t.Db, default);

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
        s.AddSingleton(_ => System.Reflection.DispatchProxy.Create<IChatNotifier, NoopNotifier>());   // a new project syncs its chat room
        s.AddScoped<ITaskFileService>(_ => throw new NotSupportedException("not used"));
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
        return new Host { T = t, App = app, Client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, Ratna = ratna, Dewi = dewi, Budi = budi };
    }

    [Fact]
    public async Task Read_save_rename_and_delete_follow_the_creator_and_department_rules()
    {
        await using var h = await StartAsync();

        var list = await h.Json<List<ProjectStatusSetDto>>(await h.Send(h.Ratna, HttpMethod.Get, "/api/projects/status-sets"));
        Assert.Equal(["Simple", "Standard", "Approval"], list.Select(s => s.Name));

        var created = await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("ICT flow", Ok3));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var made = await h.Json<ProjectStatusSetDto>(created);
        Assert.True(made.Mine);

        Assert.Contains(await h.Json<List<ProjectStatusSetDto>>(await h.Send(h.Dewi, HttpMethod.Get, "/api/projects/status-sets")), s => s.Id == made.Id);
        Assert.DoesNotContain(await h.Json<List<ProjectStatusSetDto>>(await h.Send(h.Budi, HttpMethod.Get, "/api/projects/status-sets")), s => s.Id == made.Id);

        // 403: visible but not yours; built-in. 404: not visible. 422: invalid.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Dewi, HttpMethod.Put, $"/api/projects/status-sets/{made.Id}", new { name = "Hijack" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Dewi, HttpMethod.Delete, $"/api/projects/status-sets/{made.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Budi, HttpMethod.Put, $"/api/projects/status-sets/{made.Id}", new { name = "Spy" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Budi, HttpMethod.Delete, $"/api/projects/status-sets/{made.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Ratna, HttpMethod.Delete, $"/api/projects/status-sets/{Guid.NewGuid()}")).StatusCode);
        var builtIn = await h.Send(h.Ratna, HttpMethod.Put, $"/api/projects/status-sets/{ProjectStatusSetCatalog.SimpleId}", new { name = "Mine now" });
        Assert.Equal(HttpStatusCode.Forbidden, builtIn.StatusCode);
        Assert.Equal("built_in", await h.Code(builtIn));
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Ratna, HttpMethod.Delete, $"/api/projects/status-sets/{ProjectStatusSetCatalog.StandardId}")).StatusCode);

        var noDone = await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("Bad", ("Open", "#c4c4c4", "todo"), ("Busy", "#fdab3d", "doing")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noDone.StatusCode);
        Assert.Equal("stage_required", await h.Code(noDone));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("", Ok3))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("ICT flow", Ok3))).StatusCode);   // duplicate name

        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Ratna, HttpMethod.Put, $"/api/projects/status-sets/{made.Id}", new { name = "ICT flow v2" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await h.Send(h.Ratna, HttpMethod.Delete, $"/api/projects/status-sets/{made.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync("/api/projects/status-sets")).StatusCode);
    }

    [Fact]
    public async Task Apply_endpoint_checks_the_project_role_and_the_set_and_validates_like_put_statuses()
    {
        await using var h = await StartAsync();
        var project = (await h.Json<ProjectDto>(await h.Send(h.Ratna, HttpMethod.Post, "/api/projects", new { name = "Plant 2", year = 2026, ownerId = Guid.Empty }))).Id;
        h.T.AddProjectMember(project, h.Dewi.Id, "member");
        var team = await h.Json<ProjectStatusSetDto>(await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("ICT flow", Ok3)));

        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Dewi, HttpMethod.Post, $"/api/projects/{project}/statuses/apply", new { setId = team.Id })).StatusCode);   // member, not manager
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Budi, HttpMethod.Post, $"/api/projects/{project}/statuses/apply", new { setId = team.Id })).StatusCode);   // outsider
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Ratna, HttpMethod.Post, $"/api/projects/{Guid.NewGuid()}/statuses/apply", new { setId = team.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Ratna, HttpMethod.Post, $"/api/projects/{project}/statuses/apply", new { setId = Guid.NewGuid() })).StatusCode);

        var ok = await h.Send(h.Ratna, HttpMethod.Post, $"/api/projects/{project}/statuses/apply", new { setId = team.Id });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(["Open", "Busy", "Closed"], (await h.Json<List<ProjectStatusOptionDto>>(ok)).Select(o => o.Label));
        Assert.Equal(["Open", "Busy", "Closed"], (await h.Json<List<ProjectStatusOptionDto>>(await h.Send(h.Ratna, HttpMethod.Get, $"/api/projects/{project}/statuses"))).Select(o => o.Label));

        // A set whose statuses broke the rules (edited in the database) is refused with the same 422 as PUT /statuses.
        var db = h.T.Verify();
        var row = await db.ProjectStatusSets.SingleAsync(s => s.Id == team.Id);
        row.StatusesJson = """[{"label":"Only","color":"#c4c4c4","stage":"todo"}]""";
        await db.SaveChangesAsync();
        var bad = await h.Send(h.Ratna, HttpMethod.Post, $"/api/projects/{project}/statuses/apply", new { setId = team.Id });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal("stage_required", await h.Code(bad));
    }

    [Fact]
    public async Task New_blank_project_starts_from_the_chosen_set_and_refuses_one_the_creator_cannot_see()
    {
        await using var h = await StartAsync();
        var team = await h.Json<ProjectStatusSetDto>(await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("ICT flow", Ok3)));

        async Task<List<string>> LabelsOf(User u, Guid setId, string name)
        {
            var r = await h.Send(u, HttpMethod.Post, "/api/projects", new { name, year = 2026, ownerId = Guid.Empty, statusSetId = setId });
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var id = (await h.Json<ProjectDto>(r)).Id;
            return (await h.Json<List<ProjectStatusOptionDto>>(await h.Send(u, HttpMethod.Get, $"/api/projects/{id}/statuses"))).Select(o => o.Label).ToList();
        }

        Assert.Equal(["Not started", "Working on it", "Done"], await LabelsOf(h.Ratna, ProjectStatusSetCatalog.SimpleId, "Simple one"));
        Assert.Equal(["Not started", "Working on it", "Waiting approval", "Done"], await LabelsOf(h.Ratna, ProjectStatusSetCatalog.ApprovalId, "Approval one"));
        Assert.Equal(["Not started", "Working on it", "Stuck", "Ready to check", "Done"], await LabelsOf(h.Ratna, ProjectStatusSetCatalog.StandardId, "Standard one"));
        Assert.Equal(["Open", "Busy", "Closed"], await LabelsOf(h.Dewi, team.Id, "Team one"));   // same department

        var before = await h.T.Verify().Projects.CountAsync();
        var hidden = await h.Send(h.Budi, HttpMethod.Post, "/api/projects", new { name = "Sneaky", year = 2026, ownerId = Guid.Empty, statusSetId = team.Id });
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal("status_set_not_found", await h.Code(hidden));
        Assert.Equal(before, await h.T.Verify().Projects.CountAsync());   // nothing was created

        // Omitted = what a blank project always got.
        var plain = await h.Json<ProjectDto>(await h.Send(h.Budi, HttpMethod.Post, "/api/projects", new { name = "Plain", year = 2026, ownerId = Guid.Empty }));
        Assert.Equal(5, (await h.Json<List<ProjectStatusOptionDto>>(await h.Send(h.Budi, HttpMethod.Get, $"/api/projects/{plain.Id}/statuses"))).Count);
    }

    [Fact]
    public async Task The_set_json_carries_user_ids_names_and_departments_but_no_nik_or_job_title()
    {
        await using var h = await StartAsync();
        h.Ratna.Position = "Secret Plant Manager"; h.T.Db.SaveChanges();
        await h.Send(h.Ratna, HttpMethod.Post, "/api/projects/status-sets", Body("ICT flow", Ok3));
        var json = await (await h.Send(h.Dewi, HttpMethod.Get, "/api/projects/status-sets")).Content.ReadAsStringAsync();
        Assert.Contains("\"ownerId\"", json);
        Assert.Contains("\"createdByName\":\"User R1\"", json);
        Assert.Contains("\"departmentName\":\"ICT\"", json);
        Assert.DoesNotContain("Secret Plant Manager", json);
        Assert.DoesNotContain("\"nik\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"R1\"", json);
    }

    public class NoopNotifier : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m?.ReturnType == typeof(Task) ? Task.CompletedTask : null;
    }

    private sealed class AllowAll : IPermissionEvaluator
    {
        public Task<bool> IsAllowedAsync(Guid userId, string permissionCode, string? departmentCode, CancellationToken ct = default) => Task.FromResult(true);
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
