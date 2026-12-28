using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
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

/// Theme C: a task without dates can be dropped on the Gantt timeline. The reschedule preview/apply/revert accept it,
/// give it its estimate (else 3 working days), keep the dependency auto-shift, and Undo takes the dates away again.
/// Nov 2026: 2 Mon, 3 Tue, 4 Wed, 5 Thu, 6 Fri, 9 Mon, 10 Tue, 11 Wed.
public class GanttUnscheduledSchedulerTests
{
    private static DateTime D(int day) => GanttFixture.D(day);
    private static SchedTask T(Guid id, int? s, int? e) => new(id, s is null ? null : D(s.Value), e is null ? null : D(e.Value));

    [Fact]
    public void An_unscheduled_task_gets_the_dates_it_is_dropped_on_and_counts_as_changed()
    {
        Guid a = Guid.NewGuid(), u = Guid.NewGuid();
        var r = GanttScheduler.PreviewReschedule([T(a, 2, 3), T(u, null, null)], [], null, u, D(4), "single", D(6));
        var c = Assert.Single(r.Changes);
        Assert.Equal((u, (DateTime?)null, (DateTime?)null, D(4), D(6)), (c.TaskId, c.OldStart, c.OldDue, c.NewStart, c.NewDue));
        Assert.Equal(D(3), r.OldFinish);   // "before" is the plan without the dropped task
        Assert.Equal(D(6), r.NewFinish);
    }

    [Fact]
    public void Dropping_before_a_predecessor_reports_the_broken_link_and_a_successor_is_pushed_later_in_cascade()
    {
        Guid a = Guid.NewGuid(), u = Guid.NewGuid(), b = Guid.NewGuid();
        var tasks = new[] { T(a, 2, 3), T(u, null, null), T(b, 5, 6) };
        SchedLink[] links = [new(a, u), new(u, b)];

        var single = GanttScheduler.PreviewReschedule(tasks, links, null, u, D(3), "single", D(5));
        Assert.Contains(new SchedConflict(a, u), single.Conflicts);
        Assert.Contains(new SchedConflict(u, b), single.Conflicts);
        Assert.Single(single.Changes);

        var cascade = GanttScheduler.PreviewReschedule(tasks, links, null, u, D(4), "cascade", D(6));
        Assert.Equal([u, b], cascade.Changes.Select(x => x.TaskId));
        var pushed = cascade.Changes[1];
        Assert.Equal((D(9), D(10)), (pushed.NewStart, pushed.NewDue));   // after Fri 6, over the weekend, same two days
        Assert.DoesNotContain(new SchedConflict(u, b), cascade.Conflicts);
    }

    [Fact]
    public void An_undated_task_still_is_not_part_of_the_plan_until_it_is_dropped()
    {
        Guid a = Guid.NewGuid(), u = Guid.NewGuid();
        var analysis = GanttScheduler.Analyze([T(a, 2, 3), T(u, null, null)], [new SchedLink(a, u)]);
        Assert.DoesNotContain(u, analysis.Floats.Keys);
    }
}

public class GanttUnscheduledServiceTests
{
    private static DateTime D(int day) => GanttFixture.D(day);

    private static async Task SetEstimateAsync(GanttFixture f, Guid id, decimal hours)
    {
        using var v = f.T.Verify();
        (await v.ProjectTasks.SingleAsync(t => t.Id == id)).EstimatedHours = hours;
        await v.SaveChangesAsync();
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(0.0, 3)]
    [InlineData(4.0, 1)]
    [InlineData(8.0, 1)]
    [InlineData(9.0, 2)]
    [InlineData(20.0, 3)]
    [InlineData(40.0, 5)]
    [InlineData(100000.0, 60)]
    public void Default_span_is_the_estimate_in_working_days_else_three(double? hours, int days) =>
        Assert.Equal(days, GanttService.DefaultDays(hours is null ? null : (decimal)hours));

    [Fact]
    public async Task Dropped_without_an_estimate_gets_three_working_days_over_the_weekend()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("Unscheduled", null, null);
        var g = f.G();
        var req = new RescheduleRequest(u, D(6), "single");   // a Friday, no NewDue
        var preview = (await g.PreviewRescheduleAsync(f.Member, f.ProjectId, req, default)).Value!;
        var change = Assert.Single(preview.Changes);
        Assert.Equal((D(6), D(10)), (change.NewStart, change.NewDue));   // Fri, Mon, Tue
        Assert.Equal((null, null), await f.DatesAsync(u));               // preview writes nothing

        var applied = (await g.ApplyRescheduleAsync(f.Member, f.ProjectId, req, default)).Value!;
        Assert.Equal((D(6), D(10)), await f.DatesAsync(u));
        Assert.Equal((null, null), (applied.Changes[0].OldStart, applied.Changes[0].OldDue));
        using var v = f.T.Verify();
        Assert.Equal(1, await v.ProjectTaskActivities.CountAsync(x => x.TaskId == u && x.Action == "rescheduled"));
    }

    [Fact]
    public async Task The_estimate_sets_the_span_and_holidays_are_skipped()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("Estimated", null, null);
        await SetEstimateAsync(f, u, 20);   // 20 h = 3 days
        using (var v = f.T.Verify())
        {
            v.WorkCalendarEntries.Add(new WorkCalendarEntry { Id = Guid.NewGuid(), ProjectId = f.ProjectId, Date = D(4), Kind = "holiday", Title = "Libur", CreatedById = f.Owner });
            await v.SaveChangesAsync();
        }
        var r = (await f.G().ApplyRescheduleAsync(f.Owner, f.ProjectId, new RescheduleRequest(u, D(3), "single"), default)).Value!;
        Assert.Equal((D(3), D(6)), (r.Changes[0].NewStart, r.Changes[0].NewDue));   // Tue, (Wed off), Thu, Fri
    }

    [Fact]
    public async Task A_given_due_wins_over_the_default_and_a_dated_task_is_not_given_a_span()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("U", null, null); var d = await f.TaskAsync("Dated", 2, 2);
        var g = f.G();
        await g.ApplyRescheduleAsync(f.Owner, f.ProjectId, new RescheduleRequest(u, D(3), "single", D(3)), default);
        Assert.Equal((D(3), D(3)), await f.DatesAsync(u));
        await g.ApplyRescheduleAsync(f.Owner, f.ProjectId, new RescheduleRequest(d, D(4), "single"), default);
        Assert.Equal((D(4), D(4)), await f.DatesAsync(d));   // moved, still one day
    }

    [Fact]
    public async Task Dropping_in_front_of_a_waiting_task_moves_it_after_Move_all_and_Undo_clears_every_date_again()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("U", null, null); var b = await f.TaskAsync("B", 5, 6);
        await f.LinkAsync(u, b);   // B waits for U
        var g = f.G();

        var single = new RescheduleRequest(u, D(4), "single");
        var conflict = (await g.PreviewRescheduleAsync(f.Member, f.ProjectId, single, default)).Value!;
        Assert.Equal(new GanttConflictDto(u, b), Assert.Single(conflict.Conflicts));

        var all = single with { Mode = "cascade" };
        var applied = (await g.ApplyRescheduleAsync(f.Member, f.ProjectId, all, default)).Value!;
        Assert.Equal((D(4), D(6)), await f.DatesAsync(u));
        Assert.Equal((D(9), D(10)), await f.DatesAsync(b));

        var undo = await g.RevertRescheduleAsync(f.Member, f.ProjectId,
            new RescheduleRevertRequest(applied.Changes.Select(c => new RevertChangeDto(c.TaskId, c.OldStart, c.OldDue)).ToList()), default);
        Assert.Equal(2, undo.Value!.Reverted);
        Assert.Equal((null, null), await f.DatesAsync(u));
        Assert.Equal((D(5), D(6)), await f.DatesAsync(b));
    }

    [Fact]
    public async Task The_gantt_row_of_an_undated_task_carries_its_default_span()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("U", null, null); var e = await f.TaskAsync("E", null, null); var d = await f.TaskAsync("Dated", 2, 3);
        await SetEstimateAsync(f, e, 16);
        var dto = (await f.G().GetGanttV2Async(f.Viewer, f.ProjectId, null, null, default)).Value!;
        Assert.Equal(3, dto.Rows.Single(r => r.Id == u).DefaultDays);
        Assert.Equal(2, dto.Rows.Single(r => r.Id == e).DefaultDays);
        Assert.Equal(0, dto.Rows.Single(r => r.Id == d).DefaultDays);
    }

    [Fact]
    public async Task Viewer_and_outsider_cannot_schedule_an_unscheduled_task_or_undo_it()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("U", null, null);
        var g = f.G();
        var req = new RescheduleRequest(u, D(4), "single");
        Assert.Equal("forbidden", (await g.PreviewRescheduleAsync(f.Viewer, f.ProjectId, req, default)).Error);
        Assert.Equal("forbidden", (await g.ApplyRescheduleAsync(f.Viewer, f.ProjectId, req, default)).Error);
        Assert.Equal("forbidden", (await g.ApplyRescheduleAsync(f.Outsider, f.ProjectId, req, default)).Error);
        Assert.Equal((null, null), await f.DatesAsync(u));
    }
}

/// The three routes on the real endpoint map: member 200 + projectChanged, Viewer 403 (the check is on the server).
public class GanttUnscheduledEndpointTests
{
    private sealed class Realtime : IRealtime
    {
        public List<(string Evt, object? Payload)> Events { get; } = [];
        public Task ToAllAsync(string evt, object? payload = null, CancellationToken ct = default) { lock (Events) Events.Add((evt, payload)); return Task.CompletedTask; }
        public Task ToUserAsync(string nik, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ToUsersAsync(IEnumerable<string> niks, string evt, object? payload = null, CancellationToken ct = default) => ToAllAsync(evt, payload, ct);
        public Task ToGroupAsync(string group, string evt, object? payload = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task Preview_apply_and_revert_take_an_undated_task_for_a_member_and_refuse_a_viewer()
    {
        using var f = new GanttFixture();
        var u = await f.TaskAsync("U", null, null);
        var realtime = new Realtime();
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var s = b.Services;
        s.AddScoped(_ => new IPopDbContext(f.T.Options));
        s.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        s.AddAuthorization();
        s.AddSingleton<IPermissionEvaluator, AllowAll>();
        s.AddSingleton<IRealtime>(realtime);
        s.AddSingleton<INotificationGatewayService, HubWorld.Gateway>();
        s.AddSingleton<IChatNotifier>(_ => throw new NotSupportedException("not used"));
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
        await using var app = b.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapProjects();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        async Task<HttpResponseMessage> Post(string nik, string route, object body)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{f.ProjectId}/gantt/reschedule/{route}") { Content = JsonContent.Create(body) };
            req.Headers.Add("X-Test-Nik", nik);
            return await http.SendAsync(req);
        }
        var drop = new RescheduleRequest(u, GanttFixture.D(6), "single");
        var viewerNik = f.T.Verify().Users.Single(x => x.Id == f.Viewer).Nik;
        var memberNik = f.T.Verify().Users.Single(x => x.Id == f.Member).Nik;

        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewerNik, "preview", drop)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewerNik, "apply", drop)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewerNik, "revert", new RescheduleRevertRequest([new RevertChangeDto(u, null, null)]))).StatusCode);
        Assert.Empty(realtime.Events);
        Assert.Equal((null, null), await f.DatesAsync(u));

        var preview = await Post(memberNik, "preview", drop);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal((null, null), await f.DatesAsync(u));
        var applied = await Post(memberNik, "apply", drop);
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        var body = (await applied.Content.ReadFromJsonAsync<ReschedulePreviewDto>())!;
        Assert.Equal((GanttFixture.D(6), GanttFixture.D(10)), await f.DatesAsync(u));
        Assert.Equal([("projectChanged", (object?)f.ProjectId)], realtime.Events.Select(e => (e.Evt, e.Payload)).ToList());

        var undo = await Post(memberNik, "revert", new RescheduleRevertRequest(body.Changes.Select(c => new RevertChangeDto(c.TaskId, c.OldStart, c.OldDue)).ToList()));
        Assert.Equal(HttpStatusCode.OK, undo.StatusCode);
        Assert.Equal((null, null), await f.DatesAsync(u));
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
