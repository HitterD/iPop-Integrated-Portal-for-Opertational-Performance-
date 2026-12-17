using System.Net;
using System.Text;
using Bunit;
using IPop.Web.Components.Chat;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// What the client does with the /api/chat/users/* payload an ordinary user gets: no NIK at all.
[Collection("AvatarPhotos")]
public class ChatUserClientTests
{
    private const string PhotoId = "0f1e2d3c-4b5a-4968-8776-655443322110";
    private static readonly Guid Rina = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private sealed class NoNikDirectory : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new object[]
            {
                new { id = Rina, nik = (string?)null, name = "Rina Wijaya", email = "rina@ipop.co.id", department = "Production", presenceStatus = "on", photoId = PhotoId, avatarColor = "#7d5ba6" },
                new { id = Guid.NewGuid(), nik = (string?)null, name = "Dimas Putra", email = (string?)null, department = (string?)null, presenceStatus = "off", photoId = (string?)null, avatarColor = "#2e7d5b" },
            }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void New_chat_lists_people_without_a_nik_and_draws_their_photo_and_tint_from_the_server_values()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new NoNikDirectory()) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        NewChatPerson? dm = null;
        var cut = ctx.Render<NewChatPanel>(p => p.Add(c => c.OnStartDm, (NewChatPerson x) => dm = x));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".nc-list .nc-row:not(.nc-new-group)").Count), TimeSpan.FromSeconds(3));

        var rows = cut.FindAll(".nc-list .nc-row:not(.nc-new-group)");
        var withPhoto = rows.First(r => r.TextContent.Contains("Rina")).QuerySelector(".pav")!.GetAttribute("style")!;
        Assert.Contains($"/api/photos/{PhotoId}", withPhoto);
        Assert.Contains("#7d5ba6", withPhoto);
        var plain = rows.First(r => r.TextContent.Contains("Dimas")).QuerySelector(".pav")!.GetAttribute("style")!;
        Assert.DoesNotContain("/api/photos/", plain);
        Assert.Contains("#2e7d5b", plain);

        rows.First(r => r.TextContent.Contains("Rina")).Click();
        Assert.Equal(Rina, dm?.Id);
        Assert.Null(dm?.Nik);
    }

    [Fact]
    public void A_profile_without_a_nik_keeps_the_key_the_caller_asked_with()
    {
        var d = new DirectoryEmployeeDto("", "Rina Wijaya", null, "Production", null, null, null, null, "rina@ipop.co.id", null, null, "on", UserId: Rina);
        Assert.Equal("EP-001", d.WithKey("EP-001").Nik);                       // asked by NIK: it already had it
        Assert.Equal(Rina.ToString(), d.WithKey(Rina.ToString()).Nik);          // asked by id: the id is the key
        var admin = d with { Nik = "EP-001" };
        Assert.Equal("EP-001", admin.WithKey(Rina.ToString()).Nik);             // the server's NIK (admin) wins
    }
}
