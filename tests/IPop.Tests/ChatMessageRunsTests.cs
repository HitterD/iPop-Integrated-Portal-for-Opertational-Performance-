using Bunit;
using IPop.Application.Chat;
using IPop.Web.Components.Chat;
using IPop.Web.Models;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// WhatsApp-style runs: the first bubble of a run carries the photo (left) and the coloured name (inside the bubble);
/// later bubbles carry neither (no hidden avatar button), DMs and own messages never show them.
public class ChatMessageRunsTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 5, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NameIndex_is_stable_and_inside_the_twelve_slots()
    {
        foreach (var nik in new[] { "1", "10001", "20260001", "ZZ-99", "ünï" })
        {
            var i = AvatarPalette.NameIndex(nik);
            Assert.InRange(i, 0, AvatarPalette.NameColorCount - 1);
            Assert.Equal(i, AvatarPalette.NameIndex(nik));
        }
        Assert.Equal(12, AvatarPalette.NameColorCount);
        Assert.Equal(0, AvatarPalette.NameIndex(null));
    }

    [Fact]
    public void NameIndex_uses_the_whole_palette_for_a_realistic_group()
    {
        var slots = Enumerable.Range(0, 256).Select(i => AvatarPalette.NameIndex($"2026{i:0000}")).Distinct().Count();
        Assert.Equal(AvatarPalette.NameColorCount, slots);
    }

    [Fact]
    public void MemberIndex_finds_by_user_id_first_wins_and_survives_missing_rooms()
    {
        var room = Room("group", Member("U1", "owner"), Member("U2", "member"), Member("U2", "admin"));
        Assert.Equal("owner", ChatMemberIndex.Find(room, ChatTestIds.Of("U1"))?.Role);
        Assert.Equal("member", ChatMemberIndex.Find(room, ChatTestIds.Of("U2"))?.Role);
        Assert.Null(ChatMemberIndex.Find(room, ChatTestIds.Of("U9")));
        Assert.Null(ChatMemberIndex.Find(null, ChatTestIds.Of("U1")));
        Assert.Null(ChatMemberIndex.Find(Room("group"), ChatTestIds.Of("U1")));
        Assert.Null(ChatMemberIndex.Find(room, Guid.Empty));
    }

    [Fact]
    public void MemberIndex_follows_a_swapped_member_list()
    {
        var before = Room("group", Member("U1", "member"));
        Assert.Equal("member", ChatMemberIndex.Find(before, ChatTestIds.Of("U1"))?.Role);
        var after = before with { Members = [Member("U1", "admin")] };
        Assert.Equal("admin", ChatMemberIndex.Find(after, ChatTestIds.Of("U1"))?.Role);
    }

    [Fact]
    public void First_bubble_in_a_group_shows_photo_and_coloured_name_with_role_badge()
    {
        using var ctx = CreateContext();
        var room = Room("group", Member("U1", "owner"));
        var cut = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, Msg("U1", "Rina Kartika")).Add(m => m.Room, room));

        Assert.Single(cut.FindAll("button.msg-avatar"));
        var name = cut.Find(".b-head .b-name");
        Assert.Contains($"nm-{AvatarPalette.NameIndex(ChatTestIds.Of("U1").ToString("D"))}", name.ClassName);
        Assert.Contains("Rina", name.TextContent);
        Assert.Single(cut.FindAll(".b-head .role-badge.owner"));
        // The name is inside the bubble now, not in the old pill above it.
        Assert.NotNull(cut.Find(".bubble .b-head"));
        Assert.Empty(cut.FindAll(".sender"));
    }

    [Fact]
    public void Continuation_bubble_renders_neither_photo_nor_name()
    {
        using var ctx = CreateContext();
        var room = Room("group", Member("U1", "member"));
        var cut = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, Msg("U1", "Rina Kartika")).Add(m => m.Room, room).Add(m => m.ContinuesPrev, true));

        Assert.Empty(cut.FindAll(".msg-avatar"));
        Assert.Empty(cut.FindAll(".b-head"));
        Assert.Empty(cut.FindAll(".b-name"));
    }

    [Fact]
    public void Direct_messages_never_show_photo_or_name()
    {
        using var ctx = CreateContext();
        var cut = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, Msg("U1", "Rina Kartika")).Add(m => m.Room, Room("dm", Member("U1", "member"))));

        Assert.Empty(cut.FindAll(".msg-avatar"));
        Assert.Empty(cut.FindAll(".b-head"));
    }

    [Fact]
    public void Jumbo_emoji_first_of_run_keeps_the_name_above_instead_of_inside()
    {
        using var ctx = CreateContext();
        var room = Room("group", Member("U1", "member"));
        var cut = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, Msg("U1", "Rina Kartika", "🎉")).Add(m => m.Room, room));

        Assert.Single(cut.FindAll(".bubble-wrap > .b-head.out"));
        Assert.Empty(cut.FindAll(".bubble .b-head"));
    }

    [Fact]
    public void Picture_first_of_run_gets_the_frame_and_the_name_inside_it()
    {
        using var ctx = CreateContext();
        var room = Room("group", Member("U1", "member"));
        var att = new AttachmentDto(Guid.NewGuid(), "foto.jpg", 1024, "image/jpeg", "/t/1");
        var first = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, Msg("U1", "Rina Kartika", "(attachment)", att)).Add(m => m.Room, room));
        Assert.Contains("media-framed", first.Find(".bubble").ClassName);
        Assert.Single(first.FindAll(".bubble .b-head"));

        var next = ctx.Render<MessageBubble>(p => p.Add(m => m.Message, Msg("U1", "Rina Kartika", "(attachment)", att)).Add(m => m.Room, room).Add(m => m.ContinuesPrev, true));
        Assert.DoesNotContain("media-framed", next.Find(".bubble").ClassName);
        Assert.Empty(next.FindAll(".b-head"));
    }

    private static BunitContext CreateContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        HttpClient Http() => new() { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(Http(), ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new ChatState(auth, Http()));
        ctx.Services.AddSingleton(new ChatAttachments(auth, Http(), ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(sp => new IPop.Web.Services.MediaStream(sp.GetRequiredService<AuthState>(), Http()));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<IPop.Web.Services.PeopleLinks>();
        ctx.Services.AddScoped<IPop.Web.Services.CalendarLinks>();
        return ctx;
    }

    private static MemberDto Member(string nik, string role) => new(ChatTestIds.Of(nik), nik, nik, role, "off");

    private static ChatRoomDto Room(string type, params MemberDto[] members) =>
        new(Guid.NewGuid(), type, type == "group" ? "Line 2" : null, null, members.Length, 0, members, "member", []);

    private static MessageDto Msg(string nik, string name, string content = "hi", AttachmentDto? att = null) => new(
        Guid.NewGuid(), Guid.NewGuid(), ChatTestIds.Of(nik), name, nik, "text", content,
        T0, null, false, null, null, null, null, 0, null, att is null ? [] : [att], [], [], false, Guid.NewGuid());
}
