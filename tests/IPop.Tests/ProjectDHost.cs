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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPop.Tests;

/// The real Projects endpoint map on a loopback host (same seam as ProjectStatusSetEndpointTests) for the theme D endpoint tests:
/// one project with an owner, a manager, a member, a viewer and an outsider.
internal sealed class ProjectDHost : IAsyncDisposable
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    public required TestDb T; public required WebApplication App; public required HttpClient Client;
    public required User Owner, Manager, Member, Viewer, Outsider;
    public required Guid P;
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

    public static async Task<ProjectDHost> StartAsync()
    {
        var t = new TestDb();
        var owner = t.AddUser("DH_O"); var manager = t.AddUser("DH_G"); var member = t.AddUser("DH_M"); var viewer = t.AddUser("DH_V"); var outsider = t.AddUser("DH_Z");
        var project = new ProjectService(t.Verify()).CreateProjectAsync(owner.Id, new CreateProjectRequest("DH", null, 2026, owner.Id, null, null, null, null), default).Result.Project!.Id;
        t.AddProjectMember(project, manager.Id, "manager"); t.AddProjectMember(project, member.Id); t.AddProjectMember(project, viewer.Id, "viewer");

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
        s.AddScoped<INotificationNeeds, IPop.Infrastructure.Notifications.NotificationNeeds>();
        s.AddSingleton(_ => System.Reflection.DispatchProxy.Create<IChatNotifier, NoopNotifier>());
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
        return new ProjectDHost { T = t, App = app, Client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, Owner = owner, Manager = manager, Member = member, Viewer = viewer, Outsider = outsider, P = project };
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
