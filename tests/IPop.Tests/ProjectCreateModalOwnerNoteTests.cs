using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Office rule (owner, 2026-12-17): a job title is for admins only. The "Project owner" note in New project
/// must show where the person works (department, site), whatever the people search sends.
public class ProjectCreateModalOwnerNoteTests
{
    private const string Title = "Secret Plant Manager";

    private sealed class Api(MemberSearchRow row) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Ok(object o) => new(HttpStatusCode.OK) { Content = JsonContent.Create(o) };
            return Task.FromResult(path switch
            {
                "/api/projects/templates" => Ok(Array.Empty<ProjectTemplateDto>()),
                "/api/projects/templates/categories" => Ok(Array.Empty<ProjectTemplateCategoryDto>()),
                "/api/directory/member-search" => Ok(new[] { row }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        }
    }

    private static async Task<IRenderedComponent<ProjectCreateModal>> PickOwner(BunitContext ctx, MemberSearchRow row)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new Api(row)) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new PhotoViewerState());
        ctx.Services.AddScoped<OverlayStack>();
        var cut = ctx.Render<ProjectCreateModal>(p => p.Add(x => x.Today, new DateTime(2026, 11, 2)));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pv2n-tcard")), TimeSpan.FromSeconds(3));
        await cut.InvokeAsync(() => cut.FindAll(".pv2n-tcard")[0].Click());
        await cut.InvokeAsync(() => cut.Find(".pv2-mf .pv2-btn.pri").Click());
        await cut.InvokeAsync(() => cut.Find(".pv2n-owner input").Input("sari"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".pv2n-owner .member-picker-opt")), TimeSpan.FromSeconds(3));
        await cut.InvokeAsync(() => cut.Find(".pv2n-owner .member-picker-opt").MouseDown());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".pv2n-ownernote")), TimeSpan.FromSeconds(3));
        return cut;
    }

    [Fact]
    public async Task Owner_note_shows_department_and_site_never_a_job_title()
    {
        // A people-search row that carries a position (it never should for a non-admin, but the modal must not depend on it).
        using var ctx = new BunitContext();
        var cut = await PickOwner(ctx, new MemberSearchRow("", "Sari", Title, "Quality", Guid.NewGuid(), null, "Karawang"));
        var note = cut.Find(".pv2n-ownernote").TextContent;
        Assert.Equal("Sari · Quality · Karawang", note);
        Assert.DoesNotContain(Title, cut.Markup);
    }

    [Fact]
    public async Task Owner_note_for_a_row_without_position_still_shows_the_department()
    {
        using var ctx = new BunitContext();
        var cut = await PickOwner(ctx, new MemberSearchRow("", "Sari", null, "Quality", Guid.NewGuid()));
        Assert.Equal("Sari · Quality", cut.Find(".pv2n-ownernote").TextContent);
    }
}
