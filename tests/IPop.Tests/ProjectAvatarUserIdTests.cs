using Bunit;
using IPop.Application.Projects;
using IPop.Web.Components.Projects;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 230 step C (Projects): avatars are keyed by user id. Members reach the client without a NIK
/// (ProjectNikPrivacy), and PersonAvatar still finds the photo in the /api/photos?by=id map or falls back
/// to initials on the user-id palette colour.
[Collection("AvatarPhotos")] // AvatarPhotos is a static cache
public class ProjectAvatarUserIdTests : IDisposable
{
    private static readonly Uri Api = new("http://api.test/");
    private static readonly Guid WithPhoto = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid NoPhoto = Guid.Parse("66666666-7777-8888-9999-000000000000");

    public void Dispose() => AvatarPhotos.Clear();

    private static BunitContext Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new StubHandler()) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new PeopleLinks());
        ctx.Services.AddSingleton<CalendarLinks>();
        ctx.Services.AddScoped<PhotoViewerState>();
        return ctx;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    [Fact]
    public void Header_member_avatars_use_the_user_id_photo_or_initials_without_any_nik()
    {
        AvatarPhotos.Set(Api, new Dictionary<string, string> { [AvatarPhotos.Key(WithPhoto)] = "ph1" });
        using var ctx = Context();
        var project = new ProjectDto(Guid.NewGuid(), "ERP Rollout", null, 2026, WithPhoto, "Siti Aminah", null, null, null,
            "active", 40, null, null, true, 2, 1, 1, 0, 0, 0, DateTime.UtcNow, DateTime.UtcNow);
        List<ProjectMemberDto> members =
        [
            new(WithPhoto, null, "Siti Aminah", "owner", DateTime.UtcNow),
            new(NoPhoto, null, "Budi Santoso", "member", DateTime.UtcNow),
        ];

        var cut = ctx.Render<ProjectHeader>(p => p.Add(x => x.Project, project).Add(x => x.V2, true).Add(x => x.Members, members));

        var avs = cut.FindAll(".pv2-avs .pav");
        Assert.Equal(2, avs.Count);
        Assert.Contains("http://api.test/api/photos/ph1", avs[0].GetAttribute("style"));
        Assert.Equal("BS", avs[1].TextContent.Trim());
        var style = avs[1].GetAttribute("style")!;
        Assert.DoesNotContain("url(", style);
        Assert.StartsWith($"background:{AvatarPalette.For(AvatarPhotos.Key(NoPhoto))}", style);
    }
}
