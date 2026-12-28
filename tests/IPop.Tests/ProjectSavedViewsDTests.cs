using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Theme D2, service level: what a saved view may hold (filters, Table columns, folded groups, zoom), the default view per user,
/// and who may save, share, change and delete. The permission checks live on the server, never only in the UI.
public class ProjectSavedViewsDTests
{
    private sealed class Env : IDisposable
    {
        public readonly TestDb T = new();
        public readonly User Owner, Manager, Member, Other, Viewer, Outsider;
        public readonly Guid P;
        public Env()
        {
            Owner = T.AddUser("SV_O"); Manager = T.AddUser("SV_G"); Member = T.AddUser("SV_M"); Other = T.AddUser("SV_X"); Viewer = T.AddUser("SV_V"); Outsider = T.AddUser("SV_Z");
            P = new ProjectService(T.Verify()).CreateProjectAsync(Owner.Id, new CreateProjectRequest("SV", null, 2026, Owner.Id, null, null, null, null), default).Result.Project!.Id;
            T.AddProjectMember(P, Manager.Id, "manager"); T.AddProjectMember(P, Member.Id); T.AddProjectMember(P, Other.Id); T.AddProjectMember(P, Viewer.Id, "viewer");
        }
        public ProjectService Svc() => new(T.Verify());
        public Task<SavedViewResultDto> Save(User u, string name, string state = "{\"tab\":\"1\"}", bool shared = false, bool? makeDefault = null) =>
            Svc().CreateSavedViewAsync(u.Id, P, new SaveProjectViewRequest(name, state, shared, makeDefault), default);
        public Guid? DefaultOf(User u) => T.Verify().ProjectMembers.Single(m => m.ProjectId == P && m.UserId == u.Id).DefaultViewId;
        public void Dispose() => T.Dispose();
    }

    private const string Table = "{\"tab\":\"1\",\"overdue\":true,\"cols\":{\"v\":2,\"order\":[\"task\",\"owner\",\"due\"],\"hidden\":[\"progress\"],\"widths\":{\"task\":320}},\"collapsed\":{\"table\":[\"11111111-1111-1111-1111-111111111111\"]}}";

    // ───────────── what a view may hold ─────────────

    [Fact]
    public async Task A_view_keeps_columns_and_folded_groups_in_its_state_json()
    {
        using var e = new Env();
        var r = await e.Save(e.Member, "Late table", Table);
        Assert.True(r.Success, r.Error);
        using var doc = JsonDocument.Parse(r.View!.StateJson);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("overdue").GetBoolean());
        Assert.Equal(["task", "owner", "due"], root.GetProperty("cols").GetProperty("order").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["progress"], root.GetProperty("cols").GetProperty("hidden").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(320, root.GetProperty("cols").GetProperty("widths").GetProperty("task").GetInt32());
        Assert.Single(root.GetProperty("collapsed").GetProperty("table").EnumerateArray());
    }

    [Fact]
    public void State_rules_drop_unknown_keys_clamp_widths_and_never_hide_task_or_status()
    {
        var (state, error) = ProjectViewStateRules.Clean("""
            {"tab":"7","zoom":"Month","evil":"x","status":"3f2504e0-4f89-11d3-9a0c-0305e82c3301","myTasks":true,
             "cols":{"order":["task","nope","f-3f2504e0-4f89-11d3-9a0c-0305e82c3301","<script>"],"hidden":["task","status","due"],"widths":{"due":9999,"x":1,"owner":1}},
             "collapsed":{"gantt":["22222222-2222-2222-2222-222222222222","not-a-guid"],"done":true,"table":"bad"}}
            """);
        Assert.Null(error);
        using var doc = JsonDocument.Parse(state!);
        var r = doc.RootElement;
        Assert.False(r.TryGetProperty("evil", out _));
        Assert.Equal("Month", r.GetProperty("zoom").GetString());
        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", r.GetProperty("status").GetString());   // a status option id (36 characters) is kept
        Assert.Equal(["task", "f-3f2504e0-4f89-11d3-9a0c-0305e82c3301"], r.GetProperty("cols").GetProperty("order").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["due"], r.GetProperty("cols").GetProperty("hidden").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(600, r.GetProperty("cols").GetProperty("widths").GetProperty("due").GetInt32());
        Assert.Equal(60, r.GetProperty("cols").GetProperty("widths").GetProperty("owner").GetInt32());
        Assert.False(r.GetProperty("cols").GetProperty("widths").TryGetProperty("x", out _));
        Assert.Equal(["22222222-2222-2222-2222-222222222222"], r.GetProperty("collapsed").GetProperty("gantt").EnumerateArray().Select(x => x.GetString()));
        Assert.True(r.GetProperty("collapsed").GetProperty("done").GetBoolean());
        Assert.False(r.GetProperty("collapsed").TryGetProperty("table", out _));
    }

    [Theory]
    [InlineData("3F2504E0-4F89-11D3-9A0C-0305E82C3301", "3f2504e0-4f89-11d3-9a0c-0305e82c3301")]   // an option id is normalised
    [InlineData("doing", "doing")]                                                                 // a stage word stays
    public void The_status_filter_keeps_an_option_id_or_a_stage_word(string sent, string kept)
    {
        var (state, _) = ProjectViewStateRules.Clean($"{{\"tab\":\"1\",\"status\":\"{sent}\"}}");
        Assert.Equal(kept, JsonDocument.Parse(state!).RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("not a status")]
    [InlineData("a-very-long-word-that-is-no-guid")]
    [InlineData("")]
    public void Anything_else_in_the_status_filter_is_dropped(string sent)
    {
        var (state, error) = ProjectViewStateRules.Clean($"{{\"tab\":\"1\",\"status\":\"{sent}\"}}");
        Assert.Null(error);
        Assert.False(JsonDocument.Parse(state!).RootElement.TryGetProperty("status", out _));
    }

    [Fact]
    public async Task The_status_filter_survives_save_list_and_apply_over_the_endpoints()
    {
        await using var h = await ProjectDHost.StartAsync();
        var optionId = Guid.NewGuid();
        var made = await h.Send(h.Member, HttpMethod.Post, $"/api/projects/{h.P}/views", new { name = "Stuck", stateJson = $"{{\"tab\":\"1\",\"status\":\"{optionId}\",\"overdue\":true}}" });
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        Assert.Contains(optionId.ToString(), (await h.Json<ProjectSavedViewDto>(made)).StateJson);
        var listed = await h.Json<List<ProjectSavedViewDto>>(await h.Send(h.Member, HttpMethod.Get, $"/api/projects/{h.P}/views"));
        var applied = IPop.Web.Components.Projects.ProjectViewState.Parse(listed.Single().StateJson)!;   // what the page reads when it applies the view
        Assert.Equal(optionId.ToString(), applied.Status);
        Assert.True(applied.Overdue);
        Assert.Contains("status", applied.ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "invalid_state")]
    [InlineData("", "invalid_state")]
    [InlineData("[1]", "invalid_state")]
    [InlineData("not json", "invalid_state")]
    public void State_rules_refuse_what_is_not_an_object(string? json, string code) => Assert.Equal((null, code), ProjectViewStateRules.Clean(json));

    [Fact]
    public async Task A_state_that_does_not_fit_the_stored_column_is_refused_never_cut()
    {
        using var e = new Env();
        var many = string.Join(",", Enumerable.Range(0, 30).Select(i => $"\"f-{Guid.NewGuid()}\""));
        var widths = string.Join(",", Enumerable.Range(0, 30).Select(i => $"\"f-{Guid.NewGuid()}\":{100 + i}"));
        var folded = string.Join(",", Enumerable.Range(0, 20).Select(i => $"\"{Guid.NewGuid()}\""));
        var big = $"{{\"tab\":\"1\",\"cols\":{{\"order\":[{many}],\"hidden\":[{many}],\"widths\":{{{widths}}}}},\"collapsed\":{{\"table\":[{folded}],\"gantt\":[{folded}]}}}}";
        var r = await e.Save(e.Member, "Too big", big);
        Assert.False(r.Success);
        Assert.Equal("state_too_large", r.Error);
        Assert.Equal("state_too_large", (await e.Save(e.Member, "Huge", new string(' ', 9000) + "{}")).Error);
        Assert.Equal(0, await e.T.Verify().ProjectSavedViews.CountAsync());
    }

    [Fact]
    public async Task Old_views_with_only_filters_still_load()
    {
        using var e = new Env();
        e.T.Db.ProjectSavedViews.Add(new ProjectSavedView { Id = Guid.NewGuid(), ProjectId = e.P, OwnerId = e.Member.Id, Name = "Old", StateJson = "{\"tab\":\"1\",\"overdue\":true}", CreatedAt = DateTime.UtcNow });
        e.T.Db.SaveChanges();
        var list = await e.Svc().GetSavedViewsAsync(e.P, e.Member.Id, default);
        Assert.Equal(["Old"], list!.Select(v => v.Name));
        Assert.False(list![0].IsDefault);
    }

    // ───────────── permissions ─────────────

    [Fact]
    public async Task Viewers_use_views_but_cannot_save_change_or_delete()
    {
        using var e = new Env();
        var shared = await e.Save(e.Manager, "For all", shared: true);
        Assert.Equal("forbidden", (await e.Save(e.Viewer, "Mine")).Error);
        Assert.Equal("forbidden", (await e.Svc().UpdateSavedViewAsync(e.Viewer.Id, shared.View!.Id, new SaveProjectViewRequest("Hack", "{\"tab\":\"1\"}", true), default)).Error);
        Assert.Equal("forbidden", (await e.Svc().DeleteSavedViewAsync(e.Viewer.Id, shared.View.Id, default)).Error);
        var seen = await e.Svc().GetSavedViewsAsync(e.P, e.Viewer.Id, default);
        Assert.Equal(["For all"], seen!.Select(v => v.Name));
    }

    [Fact]
    public async Task Only_owner_and_manager_share_a_view_with_the_project()
    {
        using var e = new Env();
        Assert.Equal("forbidden", (await e.Save(e.Member, "Mine", shared: true)).Error);
        Assert.True((await e.Save(e.Manager, "Team", shared: true)).Success);
        Assert.True((await e.Save(e.Owner, "Team 2", shared: true)).Success);
        var mine = (await e.Save(e.Member, "Private")).View!;
        Assert.Equal("forbidden", (await e.Svc().UpdateSavedViewAsync(e.Member.Id, mine.Id, new SaveProjectViewRequest("Private", "{\"tab\":\"1\"}", true), default)).Error);
        Assert.Equal("forbidden", (await e.Svc().UpdateSavedViewAsync(e.Other.Id, mine.Id, new SaveProjectViewRequest("Taken", "{\"tab\":\"1\"}"), default)).Error);   // not the view's owner
    }

    [Fact]
    public async Task A_private_view_is_seen_by_nobody_else_and_a_stranger_sees_nothing()
    {
        using var e = new Env();
        await e.Save(e.Member, "Secret");
        Assert.Empty((await e.Svc().GetSavedViewsAsync(e.P, e.Other.Id, default))!);
        Assert.Null(await e.Svc().GetSavedViewsAsync(e.P, e.Outsider.Id, default));
        Assert.Equal("forbidden", (await e.Svc().DeleteSavedViewAsync(e.Other.Id, (await e.Svc().GetSavedViewsAsync(e.P, e.Member.Id, default))!.Single().Id, default)).Error);
    }

    [Fact]
    public async Task Owner_and_manager_delete_a_shared_view_of_someone_else_but_not_a_private_one()
    {
        using var e = new Env();
        var privateOne = (await e.Save(e.Member, "Private")).View!;
        var team = (await e.Save(e.Manager, "Team", shared: true)).View!;
        var team2 = (await e.Save(e.Manager, "Team 2", shared: true)).View!;
        Assert.Equal("forbidden", (await e.Svc().DeleteSavedViewAsync(e.Owner.Id, privateOne.Id, default)).Error);   // private: only its owner
        Assert.True((await e.Svc().DeleteSavedViewAsync(e.Owner.Id, team.Id, default)).Success);                    // shared: the project owner may
        Assert.Equal("forbidden", (await e.Svc().DeleteSavedViewAsync(e.Member.Id, team2.Id, default)).Error);      // a plain member may not
        Assert.True((await e.Svc().DeleteSavedViewAsync(e.Member.Id, privateOne.Id, default)).Success);             // their own, yes
    }

    // ───────────── default view ─────────────

    [Fact]
    public async Task The_default_view_belongs_to_one_user_and_shows_in_the_list_only_for_them()
    {
        using var e = new Env();
        var team = (await e.Save(e.Manager, "Team board", "{\"tab\":\"0\"}", shared: true)).View!;
        Assert.True((await e.Svc().SetDefaultSavedViewAsync(e.Member.Id, e.P, team.Id, default)).Success);
        Assert.Equal(team.Id, e.DefaultOf(e.Member));
        Assert.Null(e.DefaultOf(e.Other));
        Assert.True((await e.Svc().GetSavedViewsAsync(e.P, e.Member.Id, default))!.Single().IsDefault);
        Assert.False((await e.Svc().GetSavedViewsAsync(e.P, e.Other.Id, default))!.Single().IsDefault);
        Assert.True((await e.Svc().SetDefaultSavedViewAsync(e.Member.Id, e.P, null, default)).Success);
        Assert.Null(e.DefaultOf(e.Member));
    }

    [Fact]
    public async Task A_viewer_may_pick_a_default_but_only_of_a_view_they_can_see()
    {
        using var e = new Env();
        var team = (await e.Save(e.Manager, "Team", shared: true)).View!;
        var secret = (await e.Save(e.Member, "Secret")).View!;
        Assert.True((await e.Svc().SetDefaultSavedViewAsync(e.Viewer.Id, e.P, team.Id, default)).Success);
        Assert.Equal("view_not_found", (await e.Svc().SetDefaultSavedViewAsync(e.Viewer.Id, e.P, secret.Id, default)).Error);   // someone else's private view
        Assert.Equal("view_not_found", (await e.Svc().SetDefaultSavedViewAsync(e.Viewer.Id, e.P, Guid.NewGuid(), default)).Error);
        Assert.Equal("forbidden", (await e.Svc().SetDefaultSavedViewAsync(e.Outsider.Id, e.P, team.Id, default)).Error);
        Assert.Equal("project_not_found", (await e.Svc().SetDefaultSavedViewAsync(e.Member.Id, Guid.NewGuid(), team.Id, default)).Error);
        Assert.Equal(team.Id, e.DefaultOf(e.Viewer));
    }

    [Fact]
    public async Task A_view_from_another_project_cannot_be_a_default()
    {
        using var e = new Env();
        var other = new ProjectService(e.T.Verify()).CreateProjectAsync(e.Owner.Id, new CreateProjectRequest("SV2", null, 2026, e.Owner.Id, null, null, null, null), default).Result.Project!.Id;
        var foreign = (await new ProjectService(e.T.Verify()).CreateSavedViewAsync(e.Owner.Id, other, new SaveProjectViewRequest("Elsewhere", "{\"tab\":\"1\"}", true), default)).View!;
        Assert.Equal("view_not_found", (await e.Svc().SetDefaultSavedViewAsync(e.Owner.Id, e.P, foreign.Id, default)).Error);
    }

    [Fact]
    public async Task Saving_can_make_the_view_the_default_and_updating_can_clear_it()
    {
        using var e = new Env();
        var v = (await e.Save(e.Member, "Mine", makeDefault: true)).View!;
        Assert.True(v.IsDefault);
        Assert.Equal(v.Id, e.DefaultOf(e.Member));
        var second = (await e.Save(e.Member, "Second", makeDefault: true)).View!;
        Assert.Equal(second.Id, e.DefaultOf(e.Member));   // one default per user
        var keep = await e.Svc().UpdateSavedViewAsync(e.Member.Id, second.Id, new SaveProjectViewRequest("Second", "{\"tab\":\"0\"}"), default);   // null = unchanged
        Assert.True(keep.View!.IsDefault);
        var cleared = await e.Svc().UpdateSavedViewAsync(e.Member.Id, second.Id, new SaveProjectViewRequest("Second", "{\"tab\":\"0\"}", MakeDefault: false), default);
        Assert.False(cleared.View!.IsDefault);
        Assert.Null(e.DefaultOf(e.Member));
    }

    [Fact]
    public async Task Deleting_or_unsharing_a_view_clears_the_defaults_that_pointed_at_it()
    {
        using var e = new Env();
        var team = (await e.Save(e.Manager, "Team", shared: true, makeDefault: true)).View!;
        await e.Svc().SetDefaultSavedViewAsync(e.Member.Id, e.P, team.Id, default);
        await e.Svc().SetDefaultSavedViewAsync(e.Viewer.Id, e.P, team.Id, default);
        var back = await e.Svc().UpdateSavedViewAsync(e.Manager.Id, team.Id, new SaveProjectViewRequest("Team", "{\"tab\":\"1\"}", false), default);   // private again
        Assert.True(back.Success);
        Assert.Null(e.DefaultOf(e.Member)); Assert.Null(e.DefaultOf(e.Viewer));
        Assert.Equal(team.Id, e.DefaultOf(e.Manager));   // still the owner's own
        Assert.True((await e.Svc().DeleteSavedViewAsync(e.Manager.Id, team.Id, default)).Success);
        Assert.Null(e.DefaultOf(e.Manager));
    }

    [Fact]
    public async Task The_limit_of_twenty_views_per_user_still_holds()
    {
        using var e = new Env();
        for (var i = 0; i < 20; i++) Assert.True((await e.Save(e.Member, "v" + i)).Success);
        Assert.Equal("too_many_views", (await e.Save(e.Member, "one more")).Error);
        Assert.Equal("invalid_name", (await e.Save(e.Other, new string('x', 41))).Error);
    }

    // ───────────── over the real endpoints ─────────────

    [Fact]
    public async Task Endpoints_answer_401_403_404_and_422_for_views_and_the_default()
    {
        await using var h = await ProjectDHost.StartAsync();
        var url = $"/api/projects/{h.P}/views";
        object Body(string name, string state, bool shared = false, bool? makeDefault = null) => new { name, stateJson = state, isShared = shared, makeDefault };
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Outsider, HttpMethod.Get, url)).StatusCode);   // not a member = "project_not_found"
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Viewer, HttpMethod.Post, url, Body("v", "{\"tab\":\"1\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Member, HttpMethod.Post, url, Body("v", "{\"tab\":\"1\"}", shared: true))).StatusCode);
        var bad = await h.Send(h.Member, HttpMethod.Post, url, Body("v", "[1]"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode); Assert.Equal("invalid_state", await h.Code(bad));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await h.Send(h.Member, HttpMethod.Post, url, Body("", "{\"tab\":\"1\"}"))).StatusCode);

        var made = await h.Send(h.Manager, HttpMethod.Post, url, Body("Team table", Table, shared: true, makeDefault: true));
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var view = await h.Json<ProjectSavedViewDto>(made);
        Assert.True(view.IsDefault); Assert.True(view.IsShared);
        Assert.Contains("\"cols\"", view.StateJson);

        // everybody in the project sees it; only the manager has it as default
        var seen = await h.Json<List<ProjectSavedViewDto>>(await h.Send(h.Viewer, HttpMethod.Get, url));
        Assert.Single(seen); Assert.False(seen[0].IsDefault);

        // default: 401 / 404 (project, view) / 403 (stranger) / 200 (viewer too)
        var def = $"/api/projects/{h.P}/views/default";
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.PutAsJsonAsync(def, new { viewId = view.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Outsider, HttpMethod.Put, def, new { viewId = view.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Viewer, HttpMethod.Put, def, new { viewId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Viewer, HttpMethod.Put, $"/api/projects/{Guid.NewGuid()}/views/default", new { viewId = view.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Viewer, HttpMethod.Put, def, new { viewId = view.Id })).StatusCode);
        Assert.True((await h.Json<List<ProjectSavedViewDto>>(await h.Send(h.Viewer, HttpMethod.Get, url)))[0].IsDefault);
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Viewer, HttpMethod.Put, def, new { viewId = (Guid?)null })).StatusCode);
        Assert.False((await h.Json<List<ProjectSavedViewDto>>(await h.Send(h.Viewer, HttpMethod.Get, url)))[0].IsDefault);

        // change / delete: 404 for a missing view, 403 for the wrong person, owner/manager may delete the shared one
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Manager, HttpMethod.Put, $"/api/projects/views/{Guid.NewGuid()}", Body("x", "{\"tab\":\"1\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Member, HttpMethod.Put, $"/api/projects/views/{view.Id}", Body("x", "{\"tab\":\"1\"}", true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Member, HttpMethod.Delete, $"/api/projects/views/{view.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Send(h.Viewer, HttpMethod.Delete, $"/api/projects/views/{view.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/views/{view.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Send(h.Owner, HttpMethod.Delete, $"/api/projects/views/{view.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_views_json_carries_names_and_ids_but_no_nik_or_position()
    {
        await using var h = await ProjectDHost.StartAsync();
        await h.Send(h.Manager, HttpMethod.Post, $"/api/projects/{h.P}/views", new { name = "T", stateJson = "{\"tab\":\"1\"}", isShared = true });
        var text = await (await h.Send(h.Member, HttpMethod.Get, $"/api/projects/{h.P}/views")).Content.ReadAsStringAsync();
        Assert.Contains("\"ownerName\"", text);
        Assert.DoesNotContain("\"nik\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"" + h.Manager.Nik + "\"", text);
        Assert.DoesNotContain("position", text, StringComparison.OrdinalIgnoreCase);
    }
}
