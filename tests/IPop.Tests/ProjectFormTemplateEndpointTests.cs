using System.Net;
using System.Net.Http.Json;
using IPop.Application.Projects;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Theme D over the real endpoints: the form (new answer types, target group and status) and the template Include list.
/// 401 no sign-in, 403 not allowed, 404 not there, 422 invalid, and the public form never shows a NIK or a position.
public class ProjectFormTemplateEndpointTests
{
    private static object Form(IEnumerable<object> questions, Guid? group = null, Guid? status = null) =>
        new { isOpen = true, title = "Ask", intro = "", audienceScope = "project", assigneeId = (Guid?)null, questions, intakeGroupId = group, initialStatusOptionId = status };
    private static object Q(string key, string type, string maps, string[]? options = null, bool required = false) =>
        new { key, label = key.ToUpperInvariant(), type, required, options, mapsTo = maps };
    private static readonly object Title = Q("what", "text", "title", required: true);

    [Fact]
    public async Task Saving_the_form_is_for_owner_and_manager_and_refuses_what_does_not_fit()
    {
        await using var h = await ProjectDHost.StartAsync();
        var url = $"/api/projects/{h.P}/form";
        var ok = new[] { Title, Q("n", "number", "none"), Q("y", "yesno", "none"), Q("w", "person", "owner"), Q("u", "choice", "priority", ["Low", "High"]) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.PutAsJsonAsync(url, Form(ok))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Member, HttpMethod.Put, url, Form(ok))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Viewer, HttpMethod.Put, url, Form(ok))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Put, url, Form(ok))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Manager, HttpMethod.Put, url, Form(ok))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{Guid.NewGuid()}/form", Form(ok))).StatusCode);

        async Task Refused(string code, object body)
        {
            var r = await h.Send(h.Owner, HttpMethod.Put, url, body);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            Assert.Equal(code, await h.Code(r));
        }
        await Refused("invalid_type", Form([Title, Q("a", "file", "none")]));
        await Refused("invalid_mapping", Form([Title, Q("a", "text", "owner")]));            // owner needs a Person question
        await Refused("invalid_mapping", Form([Title, Q("a", "person", "priority")]));
        await Refused("invalid_mapping", Form([Title, Q("a", "choice", "priority", ["Cheap", "Dear"])]));
        await Refused("duplicate_mapping", Form([Title, Q("a", "person", "owner"), Q("b", "person", "owner")]));
        await Refused("invalid_group", Form([Title], group: Guid.NewGuid()));
        await Refused("invalid_status", Form([Title], status: Guid.NewGuid()));
    }

    [Fact]
    public async Task The_public_form_and_submit_check_every_answer_on_the_server()
    {
        await using var h = await ProjectDHost.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{h.P}/form",
            Form([Title, Q("n", "number", "none"), Q("y", "yesno", "none"), Q("w", "person", "owner"), Q("u", "choice", "priority", ["Low", "High"])]))).StatusCode);
        var submit = $"/api/projects/forms/{h.P}/submit";
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync($"/api/projects/forms/{h.P}/public")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Get, $"/api/projects/forms/{h.P}/public")).StatusCode);   // audience: project members only
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Member, HttpMethod.Get, $"/api/projects/forms/{Guid.NewGuid()}/public")).StatusCode);

        var pub = await h.Send(h.Member, HttpMethod.Get, $"/api/projects/forms/{h.P}/public");
        var text = await pub.Content.ReadAsStringAsync();
        Assert.Contains(h.Member.Id.ToString(), text);
        Assert.DoesNotContain("\"nik\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"" + h.Member.Nik + "\"", text);
        Assert.DoesNotContain("position", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(h.Viewer.Id.ToString(), text);   // viewers cannot own a task

        async Task Refused(string code, HttpStatusCode status, Dictionary<string, string> answers)
        {
            var r = await h.Send(h.Member, HttpMethod.Post, submit, new { answers });
            Assert.Equal(status, r.StatusCode);
            Assert.Equal(code, await h.Code(r));
        }
        await Refused("invalid_number", HttpStatusCode.UnprocessableEntity, new() { ["what"] = "x", ["n"] = "abc" });
        await Refused("invalid_yesno", HttpStatusCode.UnprocessableEntity, new() { ["what"] = "x", ["y"] = "maybe" });
        await Refused("invalid_person", HttpStatusCode.UnprocessableEntity, new() { ["what"] = "x", ["w"] = h.Viewer.Id.ToString() });
        await Refused("invalid_person", HttpStatusCode.UnprocessableEntity, new() { ["what"] = "x", ["w"] = h.Outsider.Id.ToString() });
        await Refused("invalid_person", HttpStatusCode.UnprocessableEntity, new() { ["what"] = "x", ["w"] = h.Member.Nik });   // a NIK is not an id
        await Refused("invalid_choice", HttpStatusCode.UnprocessableEntity, new() { ["what"] = "x", ["u"] = "Urgent" });
        await Refused("required_missing", HttpStatusCode.UnprocessableEntity, new() { ["n"] = "5" });
        Assert.Equal(0, await h.T.Verify().ProjectTasks.CountAsync(t => t.ProjectId == h.P && t.CreatedById == h.Member.Id));

        var good = await h.Send(h.Member, HttpMethod.Post, submit, new { answers = new Dictionary<string, string> { ["what"] = "Need a laptop", ["n"] = "4500000", ["y"] = "YES", ["w"] = h.Manager.Id.ToString(), ["u"] = "High" } });
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        var task = await h.T.Verify().ProjectTasks.Include(t => t.Assignees).SingleAsync(t => t.ProjectId == h.P && t.Title == "Need a laptop");
        Assert.Equal("high", task.Priority);
        Assert.Equal([h.Manager.Id], task.Assignees.Select(a => a.UserId));
    }

    [Fact]
    public async Task The_submit_hourly_limit_and_audience_still_apply()
    {
        await using var h = await ProjectDHost.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{h.P}/form", Form([Title]))).StatusCode);
        var submit = $"/api/projects/forms/{h.P}/submit";
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.PostAsJsonAsync(submit, new { answers = new Dictionary<string, string> { ["what"] = "a" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Post, submit, new { answers = new Dictionary<string, string> { ["what"] = "a" } })).StatusCode);
        for (var i = 0; i < ProjectFormService.MaxSubmissionsPerHour; i++)
            Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Member, HttpMethod.Post, submit, new { answers = new Dictionary<string, string> { ["what"] = "r" + i } })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await h.Send(h.Member, HttpMethod.Post, submit, new { answers = new Dictionary<string, string> { ["what"] = "one more" } })).StatusCode);
    }

    [Fact]
    public async Task Template_preview_is_for_members_with_401_403_404()
    {
        await using var h = await ProjectDHost.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync($"/api/projects/{h.P}/template-preview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Get, $"/api/projects/{h.P}/template-preview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Owner, HttpMethod.Get, $"/api/projects/{Guid.NewGuid()}/template-preview")).StatusCode);
        var viewer = await h.Send(h.Viewer, HttpMethod.Get, $"/api/projects/{h.P}/template-preview");
        Assert.Equal(HttpStatusCode.OK, viewer.StatusCode);
        var text = await viewer.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"nik\"", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Saving_a_template_with_the_include_switches_over_http()
    {
        await using var h = await ProjectDHost.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Put, $"/api/projects/{h.P}/form", Form([Title]))).StatusCode);
        var r = await h.Send(h.Owner, HttpMethod.Post, "/api/projects/templates", new { name = "Mine", sourceProjectId = h.P, visibility = "private", includeForm = false, includeViews = false });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var row = await h.T.Verify().ProjectTemplates.SingleAsync(t => t.Name == "Mine");
        Assert.Null(row.FormJson);
        var all = await h.Send(h.Owner, HttpMethod.Post, "/api/projects/templates", new { name = "Everything", sourceProjectId = h.P, visibility = "private" });
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.NotNull((await h.T.Verify().ProjectTemplates.SingleAsync(t => t.Name == "Everything")).FormJson);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Post, "/api/projects/templates", new { name = "Steal", sourceProjectId = h.P, visibility = "private" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await h.Send(h.Owner, HttpMethod.Post, "/api/projects/templates", new { name = "", sourceProjectId = h.P, visibility = "private" })).StatusCode);
    }
}
