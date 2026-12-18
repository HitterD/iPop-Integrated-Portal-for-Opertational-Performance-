using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Phone.Projects;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme C on the phone: the Timeline tab is a read-only overview of the Gantt (no drag, link, baseline or edit);
/// groups fold, tasks without dates are only counted, tapping a task opens it.
public class PhoneProjectsTimelineTests
{
    private static readonly DateTime Mon = new(2026, 11, 2);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), U1 = Guid.NewGuid(), U2 = Guid.NewGuid();

    private static GanttV2Dto Dto()
    {
        var g1 = GanttUnscheduledLayoutTests.G1; var g2 = GanttUnscheduledLayoutTests.G2;
        var a = GanttUnscheduledLayoutTests.Row(A, g1, "Map current receiving flow", Mon, Mon.AddDays(6)) with
        {
            IsCritical = true, Assignees = [new GanttAssigneeDto(Guid.NewGuid(), "Ratna Dewi", "SECRET-NIK-77")],
        };
        return GanttUnscheduledLayoutTests.Dto(a, GanttUnscheduledLayoutTests.Row(B, g2, "Barcode scanner driver", Mon.AddDays(5), Mon.AddDays(10)),
            GanttUnscheduledLayoutTests.Row(U1, g1, "Print templates", null, null), GanttUnscheduledLayoutTests.Row(U2, g2, "Backup check", null, null)) with { Milestones = [] };
    }

    private sealed class Api(GanttV2Dto dto) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Calls) Calls.Add((r.Method, r.RequestUri!.AbsolutePath));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = r.RequestUri!.AbsolutePath.EndsWith("/gantt/v2") ? JsonContent.Create(dto) : JsonContent.Create(new { }) });
        }
    }

    private static (BunitContext Ctx, Api Api) Ctx()
    {
        var api = new Api(Dto());
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        return (ctx, api);
    }

    private static IRenderedComponent<TimelinePhone> Render(BunitContext ctx, List<Guid>? opened = null, bool overdue = false) =>
        ctx.Render<TimelinePhone>(p => p.Add(x => x.ProjectId, Guid.NewGuid()).Add(x => x.Today, Mon.AddDays(3)).Add(x => x.OverdueOnly, overdue)
            .Add(x => x.OnOpen, EventCallback.Factory.Create<Guid>(ctx, id => opened?.Add(id))));

    [Fact]
    public void Shows_groups_rows_and_bars_read_only_with_the_critical_one_red()
    {
        var (ctx, api) = Ctx(); using var _ = ctx;
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".m-tl-bar-t")), Wait);
        Assert.Equal(["Plan", "Build"], cut.FindAll(".m-tl-group .m-tl-name").Select(x => x.TextContent.Replace("1", "").Trim()));
        Assert.Equal(["Map current receiving flow", "Barcode scanner driver"], cut.FindAll(".m-tl-row[data-row] .m-tl-name").Select(x => x.TextContent.Trim()));
        Assert.Single(cut.FindAll(".m-tl-bar-t.crit"));
        Assert.NotEmpty(cut.FindAll(".m-tl-line"));
        // View-only: nothing to drag, resize or link, and nothing is ever written.
        Assert.Empty(cut.FindAll(".pv2g-grip, .pv2g-rs, .pv2g-hand, [data-un], .pv2g-viewbtn"));
        Assert.Empty(api.Calls.Where(c => c.Method != HttpMethod.Get));
        // No NIK or job title anywhere.
        Assert.DoesNotContain("SECRET-NIK-77", cut.Markup);
    }

    [Fact]
    public void Tasks_without_dates_are_only_counted_with_the_pointer_to_a_computer()
    {
        var (ctx, _) = Ctx(); using var _ctx = ctx;
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".m-tl-unsched")), Wait);
        Assert.Contains("2 tasks without dates", cut.Find(".m-tl-unsched").TextContent);
        Assert.Contains("on a computer", cut.Find(".m-tl-unsched").TextContent);
        Assert.DoesNotContain("Print templates", cut.Markup);   // not listed as rows, only counted
    }

    [Fact]
    public void Zoom_buttons_switch_and_Today_is_there()
    {
        var (ctx, _) = Ctx(); using var _ctx = ctx;
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".m-tl-bar-t")), Wait);
        Assert.Equal(["Week", "2 weeks", "Month"], cut.FindAll(".m-tl-seg button").Select(b => b.TextContent.Trim()));
        Assert.Contains("--px:34px", cut.Find(".m-tl-in").GetAttribute("style"));
        cut.FindAll(".m-tl-seg button")[1].Click();
        cut.WaitForAssertion(() => Assert.Contains("--px:16px", cut.Find(".m-tl-in").GetAttribute("style")), Wait);
        Assert.Equal("true", cut.FindAll(".m-tl-seg button")[1].GetAttribute("aria-pressed"));
        cut.FindAll(".m-tl-seg button")[2].Click();
        cut.WaitForAssertion(() => Assert.Contains("--px:7px", cut.Find(".m-tl-in").GetAttribute("style")), Wait);
        Assert.NotNull(cut.Find(".m-tl-today"));
    }

    [Fact]
    public void A_group_folds_into_a_summary_bar_with_its_count()
    {
        var (ctx, _) = Ctx(); using var _ctx = ctx;
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".m-tl-bar-t")), Wait);
        cut.FindAll(".m-tl-group .m-tl-name")[0].Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".m-tl-gbar")), Wait);
        Assert.Contains("1 task", cut.Find(".m-tl-gbar").TextContent);
        Assert.Equal("false", cut.FindAll(".m-tl-group .m-tl-name")[0].GetAttribute("aria-expanded"));
        Assert.Single(cut.FindAll(".m-tl-row[data-row]"));
        cut.FindAll(".m-tl-group .m-tl-name")[0].Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".m-tl-gbar")), Wait);
    }

    [Fact]
    public void Tapping_a_task_opens_it_where_its_dates_can_be_changed()
    {
        var opened = new List<Guid>();
        var (ctx, _) = Ctx(); using var _ctx = ctx;
        var cut = Render(ctx, opened);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".m-tl-row[data-row]")), Wait);
        cut.Find(".m-tl-row[data-row] .m-tl-name").Click();
        Assert.Equal([A], opened);
    }

    [Fact]
    public void The_phone_filters_apply_like_on_the_desktop_Gantt()
    {
        var (ctx, _) = Ctx(); using var _ctx = ctx;
        var cut = Render(ctx, overdue: true);   // Today is Thu 5 Nov: the 6-day task A ends 8 Nov, so nothing is overdue
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".m-tl-row[data-row]")), Wait);
    }
}
