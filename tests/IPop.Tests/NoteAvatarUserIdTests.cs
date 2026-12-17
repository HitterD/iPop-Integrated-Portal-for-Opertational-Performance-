using Bunit;
using IPop.Application.Notes;
using IPop.Web.Components.Notes;
using IPop.Web.Models;
using IPop.Web.Pages;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Item 242 step C: the Notes list draws the owner's avatar from the user id (photo from /api/photos?by=id, colour from the
/// id), never from a NIK. AvatarPhotos is a static cache, so this joins the PersonAvatar collection.
[Collection("AvatarPhotos")]
public class NoteAvatarUserIdTests : IDisposable
{
    private static readonly Uri Api = new("http://api.test/");
    private static readonly Guid Rina = Guid.Parse("0a0a0a0a-1111-2222-3333-444444444444");
    private static readonly Guid Adi = Guid.Parse("0b0b0b0b-1111-2222-3333-444444444444");

    public void Dispose() => AvatarPhotos.Clear();

    private static NoteListItemDto Page(Guid id, string owner, Guid ownerId) =>
        new(id, null, "Page " + owner, "📄", "owner", false, true, false, false, 0, 0, DateTime.UtcNow, owner, OwnerId: ownerId);

    private static BunitContext Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        ctx.Services.AddSingleton(new HttpClient { BaseAddress = Api });
        ctx.Services.AddSingleton(new AuthState(new HttpClient { BaseAddress = Api }, ctx.JSInterop.JSRuntime));
        return ctx;
    }

    [Fact]
    public void The_owner_avatar_in_the_notes_list_comes_from_the_user_id_map()
    {
        using var ctx = Context();
        AvatarPhotos.Set(Api, new Dictionary<string, string> { [Rina.ToString()] = "rina-photo" });
        var sidebar = new NoteSidebarDto([Page(Guid.NewGuid(), "Rina S", Rina), Page(Guid.NewGuid(), "Adi P", Adi)], []);

        var cut = ctx.Render<NoteListPage>(p => p.Add(a => a.Sidebar, sidebar));

        var avatars = cut.FindAll(".pav");
        Assert.Equal(2, avatars.Count);
        var rina = avatars.Single(a => a.TextContent.Trim() == "RS");
        var adi = avatars.Single(a => a.TextContent.Trim() == "AP");
        Assert.Contains("http://api.test/api/photos/rina-photo", rina.GetAttribute("style"));
        Assert.DoesNotContain("url(", adi.GetAttribute("style"));
        Assert.StartsWith($"background:{AvatarPalette.For(Adi.ToString())}", adi.GetAttribute("style"));
    }

    [Fact]
    public void A_page_without_an_owner_id_shows_initials_not_somebody_elses_photo()
    {
        using var ctx = Context();
        AvatarPhotos.Set(Api, new Dictionary<string, string> { [Rina.ToString()] = "rina-photo" });
        var old = Page(Guid.NewGuid(), "Rina S", Rina) with { OwnerId = null };

        var cut = ctx.Render<NoteListPage>(p => p.Add(a => a.Sidebar, new NoteSidebarDto([old], [])));

        Assert.DoesNotContain("url(", cut.Find(".pav").GetAttribute("style"));
    }

    [Fact]
    public void A_collaborator_presence_id_becomes_a_user_id_and_a_bad_one_is_ignored()
    {
        Assert.Equal(Rina, new Notes.PresenceUser("Rina", Rina.ToString(), "#000").UserId);
        Assert.Null(new Notes.PresenceUser("Rina", "", "#000").UserId);
        Assert.Null(new Notes.PresenceUser("Rina", null, "#000").UserId);
        Assert.Null(new Notes.PresenceUser("Rina", "1234567", "#000").UserId);   // an old tab's NIK is never taken for an id
    }

    /// Send-to-chat: the DM avatar comes from RoomListDto.RecipientUserId; no Notes file reads a RecipientNik or draws a PersonAvatar from a NIK.
    [Fact]
    public void Send_to_chat_dm_avatar_uses_the_recipient_user_id_and_notes_never_uses_a_nik()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "IPop.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var web = Path.Combine(root!.FullName, "src", "IPop.Web");

        var razor = File.ReadAllText(Path.Combine(web, "Pages", "Notes.razor"));
        Assert.Contains("<PersonAvatar UserId=\"@r.RecipientUserId\"", razor);

        var files = new[] { Path.Combine(web, "Pages"), Path.Combine(web, "Components", "Notes"), Path.Combine(web, "Components", "Phone", "Notes") }
            .Where(System.IO.Directory.Exists)
            .SelectMany(d => System.IO.Directory.EnumerateFiles(d, "*.*", SearchOption.AllDirectories))
            .Where(f => Path.GetFileName(f).StartsWith("Notes", StringComparison.Ordinal) || !f.Contains($"{Path.DirectorySeparatorChar}Pages{Path.DirectorySeparatorChar}"))
            .Where(f => f.EndsWith(".razor") || f.EndsWith(".cs"))
            .ToList();
        Assert.Contains(files, f => f.EndsWith("Notes.razor"));
        foreach (var f in files)
        {
            var text = File.ReadAllText(f);
            Assert.False(text.Contains("RecipientNik"), $"{Path.GetFileName(f)} still reads RecipientNik");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"<PersonAvatar\b[^>]*\bNik="), $"{Path.GetFileName(f)} draws a PersonAvatar from a NIK");
        }
    }
}
