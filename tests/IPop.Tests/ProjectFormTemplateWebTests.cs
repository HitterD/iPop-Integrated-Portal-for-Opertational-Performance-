using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Theme D (web): the Form builder with the new answer types, target group and status; the requester's form (number, yes/no,
/// person); and the Save as template dialog with its Include list.
public class ProjectFormTemplateWebTests
{
    private sealed class Api : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Path, string Body)> Calls = [];
        public Func<HttpRequestMessage, string, HttpResponseMessage?>? Override;
        /// While set, the template preview waits for it (so a test can look at the dialog before the list arrives).
        public Task? PreviewGate;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((r.Method, r.RequestUri!.AbsolutePath, body));
            if (PreviewGate is { } gate && r.RequestUri!.AbsolutePath.EndsWith("/template-preview")) await gate;
            return Override?.Invoke(r, body) ?? new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        public int Count(HttpMethod m, string suffix) { lock (Calls) return Calls.Count(c => c.Method == m && c.Path.EndsWith(suffix)); }
        public string LastBody(HttpMethod m, string suffix) { lock (Calls) return Calls.Last(c => c.Method == m && c.Path.EndsWith(suffix)).Body; }
    }

    private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK) { Content = JsonContent.Create(o) };

    private static (BunitContext Ctx, Api Api, ToastService Toasts) NewContext(Func<HttpRequestMessage, string, HttpResponseMessage?>? over = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var api = new Api { Override = over };
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(toasts);
        return (ctx, api, toasts);
    }

    private static readonly Guid P1 = Guid.NewGuid(), G1 = Guid.NewGuid(), G2 = Guid.NewGuid(), S1 = Guid.NewGuid(), S2 = Guid.NewGuid(), Done = Guid.NewGuid(), Rina = Guid.NewGuid(), Dewi = Guid.NewGuid();
    private static FormQuestionDto Q(string key, string label, string type, string maps, bool req = false, string[]? opts = null) => new(key, label, type, req, opts, maps);

    private static ProjectFormDto Form(Guid? group = null, Guid? status = null) => new(P1, true, "Request for the ERP team", "Ask for a change.", "project", null, null, group,
        [Q("what", "What do you need?", "text", "title", true), Q("cost", "Budget", "number", "none"), Q("rush", "Rush?", "yesno", "none"),
         Q("who", "Contact", "person", "owner"), Q("pri", "Urgency", "choice", "priority", false, ["Low", "High"])], 0, status);

    private static readonly List<ProjectGroupDto> Groups = [new(G1, P1, "Intake", "#8E8E93", 0, 0, 0, 0), new(G2, P1, "Build", "#00c875", 100, 0, 0, 0)];
    private static readonly List<ProjectStatusOptionDto> Statuses =
        [new(S1, "Not started", "#c4c4c4", "todo", 0, 0), new(S2, "Working on it", "#fdab3d", "doing", 1, 0), new(Done, "Done", "#00c875", "done", 2, 0)];

    private static HttpResponseMessage? FormApi(HttpRequestMessage r, string body)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/form")) return Json(Form());
        return null;
    }

    private static IRenderedComponent<ProjectFormBuilder> RenderBuilder(BunitContext ctx) =>
        ctx.Render<ProjectFormBuilder>(p => p.Add(x => x.ProjectId, P1).Add(x => x.CanManage, true).Add(x => x.ProjectName, "ERP")
            .Add(x => x.Groups, Groups).Add(x => x.StatusOptions, Statuses)
            .Add(x => x.Members, [new ProjectMemberDto(Rina, null, "Rina", "member", DateTime.UtcNow), new ProjectMemberDto(Dewi, null, "Dewi", "viewer", DateTime.UtcNow)]));

    // ───────── builder ─────────

    [Fact]
    public void Builder_offers_the_seven_answer_types_and_only_valid_Fills_for_each()
    {
        var (ctx, _, _) = NewContext(FormApi);
        using var _c = ctx;
        var cut = RenderBuilder(ctx);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".pv2fm-q").Count));
        cut.Find("[data-q=cost] .pv2fm-qmain").Click();   // open the editor of "Budget" (number)
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-q-edit=cost]")));
        var types = cut.FindAll("[data-q-edit=cost] [data-type]").Select(b => b.GetAttribute("data-type")).ToList();
        Assert.Equal(["text", "longtext", "choice", "date", "number", "yesno", "person"], types);
        Assert.Equal(3, cut.FindAll("[data-q-edit=cost] .pv2fm-type em").Count);   // the three new ones are marked
        var fills = cut.FindAll("[data-q-edit=cost] select option").Select(o => o.GetAttribute("value")).ToList();
        Assert.DoesNotContain("title", fills); Assert.DoesNotContain("owner", fills); Assert.DoesNotContain("priority", fills); Assert.DoesNotContain("dueDate", fills);
        Assert.Contains("description", fills); Assert.Contains("none", fills);
    }

    [Fact]
    public void Builder_changing_the_type_autosaves_the_new_type()
    {
        var (ctx, api, _) = NewContext(FormApi);
        using var _c = ctx;
        var cut = RenderBuilder(ctx);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".pv2fm-q").Count));
        cut.Find("[data-q=rush] .pv2fm-qmain").Click();
        cut.Find("[data-q-edit=rush] [data-type=person]").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, api.Count(HttpMethod.Put, "/form")), TimeSpan.FromSeconds(4));
        using var doc = JsonDocument.Parse(api.LastBody(HttpMethod.Put, "/form"));
        var rush = doc.RootElement.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("key").GetString() == "rush");
        Assert.Equal("person", rush.GetProperty("type").GetString());
    }

    [Fact]
    public void Builder_target_group_and_status_are_saved_and_a_done_status_is_not_offered()
    {
        var (ctx, api, _) = NewContext(FormApi);
        using var _c = ctx;
        var cut = RenderBuilder(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-form-target]")));
        Assert.Equal(["Not started", "Working on it"], cut.FindAll("#pv2fm-status option").Select(o => o.TextContent));
        Assert.Equal(["Intake", "Build"], cut.FindAll("#pv2fm-group option").Select(o => o.TextContent));
        cut.Find("#pv2fm-group").Change(G2.ToString());
        cut.Find("#pv2fm-status").Change(S2.ToString());
        cut.WaitForAssertion(() => Assert.True(api.Count(HttpMethod.Put, "/form") >= 1), TimeSpan.FromSeconds(4));
        using var doc = JsonDocument.Parse(api.LastBody(HttpMethod.Put, "/form"));
        Assert.Equal(G2.ToString(), doc.RootElement.GetProperty("intakeGroupId").GetString());
        Assert.Equal(S2.ToString(), doc.RootElement.GetProperty("initialStatusOptionId").GetString());
    }

    [Fact]
    public void Builder_preview_lists_the_assignable_members_for_a_Person_question_without_a_nik()
    {
        var (ctx, _, _) = NewContext(FormApi);
        using var _c = ctx;
        var cut = RenderBuilder(ctx);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pv2fm-right select")));
        var people = cut.FindAll(".pv2fm-right select option").Select(o => o.TextContent).ToList();
        Assert.Contains("Rina", people);
        Assert.DoesNotContain("Dewi", people);   // a viewer cannot own a task
    }

    [Fact]
    public void Builder_choice_options_are_chips_and_a_priority_question_refuses_other_words()
    {
        var (ctx, _, _) = NewContext(FormApi);
        using var _c = ctx;
        var cut = RenderBuilder(ctx);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".pv2fm-q").Count));
        cut.Find("[data-q=pri] .pv2fm-qmain").Click();
        Assert.Equal(["Low", "High"], cut.FindAll("[data-q-edit=pri] .pv2fm-chip-o").Select(c => c.TextContent.Trim()));
        var input = cut.Find("[data-q-edit=pri] .pv2fm-chip-in");
        input.Input("Cheap");
        input.KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        Assert.Contains("Urgent, High, Medium, Normal or Low", cut.Find("[data-q-edit=pri] .pv2fm-err").TextContent);
        cut.Find("[data-q-edit=pri] .pv2fm-chip-in").Input("Urgent");
        cut.Find("[data-q-edit=pri] .pv2fm-chip-in").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        Assert.Equal(["Low", "High", "Urgent"], cut.FindAll("[data-q-edit=pri] .pv2fm-chip-o").Select(c => c.TextContent.Trim()));
    }

    [Fact]
    public void Viewer_or_member_gets_no_builder_controls()
    {
        var (ctx, _, _) = NewContext((r, b) => r.RequestUri!.AbsolutePath.EndsWith("/public") ? Json(new PublicFormDto(P1, "ERP", "#2e9d6b", "T", "", Form().Questions, [new FormPersonDto(Rina, "Rina", "ICT")])) : FormApi(r, b));
        using var _c = ctx;
        var cut = ctx.Render<ProjectFormBuilder>(p => p.Add(x => x.ProjectId, P1).Add(x => x.CanManage, false));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-act=formsend]")));
        Assert.Empty(cut.FindAll("[data-form-target]"));
        Assert.Empty(cut.FindAll("[data-type]"));
    }

    // ───────── pure rules ─────────

    [Fact]
    public void ChangeType_keeps_the_column_only_while_it_still_fits()
    {
        var number = ProjectFormUi.ChangeType(Q("a", "A", "text", "title"), "number", []);
        Assert.Equal(("number", "none"), (number.Type, number.MapsTo));                       // a number cannot be the task name
        var person = ProjectFormUi.ChangeType(Q("a", "A", "text", "description"), "person", []);
        Assert.Equal("description", person.MapsTo);
        var choice = ProjectFormUi.ChangeType(Q("a", "A", "text", "none"), "choice", []);
        Assert.Equal(["Option 1", "Option 2"], choice.Options);
        Assert.True(ProjectFormUi.AsButtons(Q("a", "A", "choice", "none", opts: ["1", "2", "3", "4"])));
        Assert.False(ProjectFormUi.AsButtons(Q("a", "A", "choice", "none", opts: ["1", "2", "3", "4", "5"])));
    }

    [Fact]
    public void Picking_Priority_replaces_unsuitable_choices_and_owner_needs_a_Person_question()
    {
        var q = ProjectFormUi.ChangeMap(Q("a", "A", "choice", "none", opts: ["Cheap", "Dear"]), "priority");
        Assert.Equal(ProjectFormUi.DefaultPriorityChoices, q.Options);
        Assert.Contains(("owner", "Owner"), ProjectFormUi.MapOptions(Q("a", "A", "person", "none"), []));
        Assert.DoesNotContain(ProjectFormUi.MapOptions(Q("a", "A", "text", "none"), []), m => m.Value == "owner");
    }

    // ───────── the requester's form ─────────

    private static PublicFormDto Public(params FormPersonDto[] people) => new(P1, "ERP", "#2e9d6b", "Request for the ERP team", "", Form().Questions, people);

    [Fact]
    public void Requester_sees_number_yesno_person_and_priority_tiles_and_sends_normalised_answers()
    {
        var (ctx, api, _) = NewContext((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/public") ? Json(Public(new FormPersonDto(Rina, "Rina", "ICT"), new FormPersonDto(Dewi, "Dewi", "HC")))
            : r.RequestUri.AbsolutePath.EndsWith("/submit") ? Json(new SubmitFormResultDto(Guid.NewGuid(), "Laptop")) : null);
        using var _c = ctx;
        var cut = ctx.Render<ProjectRequestForm>(p => p.Add(x => x.ProjectId, P1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("input[type=number]")));
        Assert.Equal(["Choose a person…", "Rina · ICT", "Dewi · HC"], cut.FindAll("select option").Select(o => o.TextContent));
        Assert.Equal(["Low", "High"], cut.FindAll("[data-opt]").Where(b => b.GetAttribute("data-opt") is "Low" or "High").Select(b => b.TextContent));   // 2 choices = tiles
        cut.Find("input[type=text]").Input("Laptop");
        cut.Find("input[type=number]").Input("4500000");
        cut.Find("[data-opt=yes]").Click();
        cut.Find("select").Change(Rina.ToString());
        cut.Find("[data-opt=High]").Click();
        cut.Find("[data-act=formsend]").Click();
        cut.WaitForAssertion(() => Assert.Contains("Request sent", cut.Markup));
        using var doc = JsonDocument.Parse(api.LastBody(HttpMethod.Post, "/submit"));
        var a = doc.RootElement.GetProperty("answers");
        Assert.Equal(("Laptop", "4500000", "yes", Rina.ToString(), "High"),
            (a.GetProperty("what").GetString(), a.GetProperty("cost").GetString(), a.GetProperty("rush").GetString(), a.GetProperty("who").GetString(), a.GetProperty("pri").GetString()));
        Assert.DoesNotContain("nik", cut.Markup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_chosen_tile_clears_when_clicked_again_and_the_unanswered_ones_are_not_sent()
    {
        var (ctx, api, _) = NewContext((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/public") ? Json(Public(new FormPersonDto(Rina, "Rina", null)))
            : r.RequestUri.AbsolutePath.EndsWith("/submit") ? Json(new SubmitFormResultDto(Guid.NewGuid(), "x")) : null);
        using var _c = ctx;
        var cut = ctx.Render<ProjectRequestForm>(p => p.Add(x => x.ProjectId, P1));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-opt=yes]")));
        cut.Find("[data-opt=yes]").Click();
        Assert.Equal("true", cut.Find("[data-opt=yes]").GetAttribute("aria-checked"));
        cut.Find("[data-opt=yes]").Click();
        Assert.Equal("false", cut.Find("[data-opt=yes]").GetAttribute("aria-checked"));
        cut.Find("input[type=text]").Input("Only a name");
        cut.Find("[data-act=formsend]").Click();
        cut.WaitForAssertion(() => Assert.Equal(1, api.Count(HttpMethod.Post, "/submit")));
        using var doc = JsonDocument.Parse(api.LastBody(HttpMethod.Post, "/submit"));
        Assert.Equal(["what"], doc.RootElement.GetProperty("answers").EnumerateObject().Select(p => p.Name));
    }

    // ───────── Save as template ─────────

    private static TemplateSourcePreviewDto Preview(bool withForm = true) => new(12, 2,
        [new("Intake", "#8E8E93"), new("Build", "#00c875")], [new("Not started", "#c4c4c4", "todo"), new("Done", "#00c875", "done")],
        [new("Cost", "Number")], ["Done → archive"], withForm ? new TemplatePreviewFormDto("Request for the ERP team", 5) : null, ["Late this week", "Go-live board"]);

    private static ProjectDto Project() => new(P1, "ERP Rollout", "About ERP", 2026, Guid.NewGuid(), "Bagas", null, null, null, "active", 40, null, null, true, 3, 12, 0, 0, 0, 0, DateTime.UtcNow, DateTime.UtcNow);

    private static HttpResponseMessage? TemplateApi(HttpRequestMessage r, string _, TemplateSourcePreviewDto? preview = null)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/template-preview")) return Json(preview ?? Preview());
        if (path.EndsWith("/templates/scope")) return Json(new { departmentId = Guid.NewGuid(), departmentName = "ICT" });
        if (path.EndsWith("/templates") && r.Method == HttpMethod.Post) return Json(new { id = Guid.NewGuid() });
        return null;
    }

    [Fact]
    public void Dialog_lists_what_will_be_saved_with_its_contents()
    {
        var (ctx, _, _) = NewContext((r, b) => TemplateApi(r, b));
        using var _c = ctx;
        var cut = ctx.Render<ProjectSaveTemplateDialog>(p => p.Add(x => x.Project, Project()));
        cut.WaitForAssertion(() => Assert.Contains("12 tasks", cut.Find("[data-tpl-include]").TextContent));
        var text = cut.Find("[data-tpl-include]").TextContent;
        Assert.Contains("Groups", text); Assert.DoesNotContain("Sections", text);
        Assert.Contains("Not started", cut.Find("[data-inc=statuses]").TextContent);
        Assert.Contains("Cost · Number", cut.Find("[data-inc=columns]").TextContent);
        Assert.Contains("Done → archive", cut.Find("[data-inc=automations]").TextContent);
        Assert.Contains("Request for the ERP team · 5 questions", cut.Find("[data-inc=form]").TextContent);
        Assert.Contains("\"Late this week\"", cut.Find("[data-inc=views]").TextContent);
        Assert.Contains("Comments & attachments", text);
    }

    [Fact]
    public void Dialog_saves_the_ticks_and_a_left_out_part_is_not_sent()
    {
        var (ctx, api, toasts) = NewContext((r, b) => TemplateApi(r, b));
        using var _c = ctx;
        var closed = false;
        var cut = ctx.Render<ProjectSaveTemplateDialog>(p => p.Add(x => x.Project, Project()).Add(x => x.OnClose, Microsoft.AspNetCore.Components.EventCallback.Factory.Create(ctx, () => closed = true)));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-inc=views] input")));
        cut.Find("[data-inc=statuses] input").Change(false);
        cut.Find("[data-inc=views] input").Change(false);
        cut.Find(".rep-btn.pri").Click();
        cut.WaitForAssertion(() => Assert.True(closed));
        using var doc = JsonDocument.Parse(api.LastBody(HttpMethod.Post, "/templates"));
        var root = doc.RootElement;
        Assert.Equal(P1.ToString(), root.GetProperty("sourceProjectId").GetString());
        Assert.False(root.GetProperty("includeStatuses").GetBoolean());
        Assert.False(root.GetProperty("includeViews").GetBoolean());
        Assert.True(root.GetProperty("includeColumns").GetBoolean());
        Assert.True(root.GetProperty("includeForm").GetBoolean());
        Assert.Contains(toasts.Active, t => t.Message.Contains("saved"));
    }

    [Fact]
    public void Dialog_parts_the_project_does_not_have_cannot_be_ticked_and_an_empty_name_shakes()
    {
        var empty = new TemplateSourcePreviewDto(0, 0, [], [], [], [], null, []);
        var (ctx, api, _) = NewContext((r, b) => TemplateApi(r, b, empty));
        using var _c = ctx;
        var cut = ctx.Render<ProjectSaveTemplateDialog>(p => p.Add(x => x.Project, Project()));
        cut.WaitForAssertion(() => Assert.Contains("No request form yet", cut.Find("[data-inc=form]").TextContent));
        Assert.NotNull(cut.Find("[data-inc=form] input").GetAttribute("disabled"));
        Assert.NotNull(cut.Find("[data-inc=views] input").GetAttribute("disabled"));
        cut.Find("#ph-tpl-name").Input("   ");
        cut.Find(".rep-btn.pri").Click();
        Assert.Equal(0, api.Count(HttpMethod.Post, "/templates"));
        Assert.Contains("err", cut.Find("#ph-tpl-name").ClassName);
    }

    [Fact]
    public void Dialog_shows_the_servers_refusal()
    {
        var (ctx, _, toasts) = NewContext((r, b) => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/templates")
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) : TemplateApi(r, b));
        using var _c = ctx;
        var cut = ctx.Render<ProjectSaveTemplateDialog>(p => p.Add(x => x.Project, Project()));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".rep-btn.pri")));
        cut.Find(".rep-btn.pri").Click();
        cut.WaitForAssertion(() => Assert.Contains(toasts.Active, t => t.Message.Contains("permission")));
    }

    [Fact]
    public void Dialog_renders_while_the_preview_is_still_loading()
    {
        var gate = new TaskCompletionSource();
        var (ctx, api, _) = NewContext((r, b) => TemplateApi(r, b));
        using var _c = ctx;
        api.PreviewGate = gate.Task;
        var cut = ctx.Render<ProjectSaveTemplateDialog>(p => p.Add(x => x.Project, Project()));
        Assert.Contains("Request form", cut.Find("[data-inc=form]").TextContent);   // no NullReferenceException before the list arrives
        Assert.Contains("Automations", cut.Find("[data-inc=automations]").TextContent);
        gate.SetResult();
        cut.WaitForAssertion(() => Assert.Contains("12 tasks", cut.Find("[data-tpl-include]").TextContent));
    }
}
