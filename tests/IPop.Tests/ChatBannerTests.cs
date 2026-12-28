using Bunit;
using IPop.Application.Chat;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

public class ChatBannerTests
{
    private static readonly Guid RoomId = Guid.NewGuid();

    private static MessageDto Msg(string content = "Halo tim", string type = "text", Guid? room = null) => new(
        Guid.NewGuid(), room ?? RoomId, Guid.NewGuid(), "Budi", "U2", type, content,
        DateTime.UtcNow, null, false, null, null, null, null, 0, null, [], [], [], false, Guid.NewGuid());

    private static RoomListDto Group(string name = "Tim Ops") => new(RoomId, "group", name, null, null, null, null,
        0, false, false, false, null, false, false, null);

    private static RoomListDto Dm() => new(RoomId, "dm", null, "U2", "Budi", null, null,
        0, false, false, false, null, false, false, null);

    private static IncomingChatMessage In(MessageDto? m = null, RoomListDto? room = null,
        bool active = false, bool mention = false, bool muted = false)
        => new(m ?? Msg(), room ?? Group(), active, mention, muted);

    private static NotificationState State(BunitContext ctx)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        return new NotificationState(auth, http, new ToastService(), ctx.JSInterop.JSRuntime);
    }

    [Fact]
    public async Task Busy_shows_no_chat_banner_until_back_online()
    {
        using var ctx = new BunitContext();
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, ctx.JSInterop.JSRuntime);
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var s = new NotificationState(auth, http, new ToastService(), ctx.JSInterop.JSRuntime);
        await s.RefreshNotifierPresenceAsync();

        auth.MyStatus = "busy";
        s.ShowChatMessage(In(Msg("sst")), "/home");
        Assert.Empty(s.ChatPopups);
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier.StartsWith("ipopSound"));

        auth.MyStatus = "on";
        s.ShowChatMessage(In(Msg("halo")), "/home");
        Assert.Single(s.ChatPopups);
    }

    [Fact]
    public async Task Muted_rooms_mentions_and_system_messages_raise_no_popup()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();

        s.ShowChatMessage(In(muted: true), "/home");
        // Mentions/emergencies arrive as server notifications already.
        s.ShowChatMessage(In(mention: true), "/home");
        s.ShowChatMessage(In(Msg(type: "emergency")), "/home");
        s.ShowChatMessage(In(Msg(type: "system")), "/home");

        Assert.Empty(s.ChatPopups);
    }

    [Fact]
    public async Task Dm_card_is_named_after_the_person_and_attachment_only_gets_a_preview()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();
        var m = Msg("") with { Attachments = [new AttachmentDto(Guid.NewGuid(), "a.pdf", 10, "application/pdf", null)] };

        s.ShowChatMessage(In(m, Dm()), "/home");

        var card = Assert.Single(s.ChatPopups);
        Assert.Equal("Budi", card.RoomName);
        Assert.Equal("Sent a.pdf", Assert.Single(card.VisibleMessages).Text);
        Assert.Equal($"/chat/{RoomId:D}", card.TargetUrl);
    }

    [Fact]
    public async Task Messages_from_one_room_fold_into_one_card()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();

        s.ShowChatMessage(In(Msg("satu")), "/home");
        s.ShowChatMessage(In(Msg("dua")), "/home");
        s.ShowChatMessage(In(Msg("tiga")), "/home");

        var card = Assert.Single(s.ChatPopups);
        Assert.Equal("Tim Ops", card.RoomName);
        Assert.Equal(3, card.TotalUnreadCount);
        Assert.Equal(3, card.VisibleMessages.Count);
        Assert.Equal("tiga", card.VisibleMessages[^1].Text);
        Assert.Empty(s.RecentNotifications); // popup only, never the bell
    }

    [Fact]
    public async Task Other_rooms_get_their_own_card_and_opening_a_room_clears_it()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();
        var other = Guid.NewGuid();

        s.ShowChatMessage(In(Msg()), "/home");
        s.ShowChatMessage(In(Msg(room: other), room: Group("Finance") with { Id = other }), "/home");
        Assert.Equal(2, s.ChatPopups.Count);
        Assert.Equal("Finance", s.ActiveChatPopup?.RoomName);
        Assert.Single(s.OtherChatPopups);

        s.ClearChatBanner(RoomId);
        Assert.Equal("Finance", Assert.Single(s.ChatPopups).RoomName);
    }

    [Fact]
    public async Task Chat_banner_leaves_windows_toasts_to_web_push()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();

        s.ShowChatMessage(In(Msg("satu")), "/home");
        s.ShowChatMessage(In(Msg("dua")), "/home");

        // The service worker shows the toast (server push); the page never raises its own.
        Assert.Empty(ctx.JSInterop.Invocations["ipop.desktopNotify"]);
    }

    [Fact]
    public void Muted_room_raises_no_desktop_notification()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);

        s.ShowChatMessage(In(muted: true), "/home");

        Assert.Empty(ctx.JSInterop.Invocations["ipop.desktopNotify"]);
    }

    [Fact]
    public async Task Dismissed_card_starts_counting_again()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();

        s.ShowChatMessage(In(Msg()), "/home");
        s.DismissChatPopup(RoomId);
        s.ShowChatMessage(In(Msg("lagi")), "/home");

        var card = Assert.Single(s.ChatPopups);
        Assert.Equal("Tim Ops", card.RoomName);
        Assert.Equal(1, card.TotalUnreadCount);
    }
    [Fact]
    public async Task Chat_burst_plays_the_room_sound_once()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync(); // the first sound waits for "is the Notifier on this PC?" (BIGIS 71)
        s.ShowChatMessage(In(Msg("satu"), Dm()), "/home");
        s.ShowChatMessage(In(Msg("dua"), Dm()), "/home");

        var play = Assert.Single(ctx.JSInterop.Invocations["ipopSound.playFor"]);
        Assert.Equal("dm", play.Arguments[0]);
    }

    [Fact]
    public async Task Group_message_plays_the_group_sound()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        await s.RefreshNotifierPresenceAsync();
        s.ShowChatMessage(In(), "/home");

        Assert.Equal("group", Assert.Single(ctx.JSInterop.Invocations["ipopSound.playFor"]).Arguments[0]);
    }

    [Fact]
    public void Open_room_gets_only_a_soft_tick()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        s.ShowChatMessage(In(active: true), $"/chat/{RoomId}");

        Assert.Empty(s.ActiveBanners);
        Assert.Empty(s.ChatPopups);
        Assert.Empty(ctx.JSInterop.Invocations["ipopSound.playFor"]);
        Assert.Equal("tick", Assert.Single(ctx.JSInterop.Invocations["ipopSound.play"]).Arguments[0]);
    }

    [Fact]
    public void Muted_open_room_is_silent()
    {
        using var ctx = new BunitContext();
        var s = State(ctx);
        s.ShowChatMessage(In(active: true, muted: true), $"/chat/{RoomId}");

        Assert.Empty(ctx.JSInterop.Invocations["ipopSound.play"]);
    }

    [Theory]
    [InlineData("chat.mention", null, "mention", false)]
    [InlineData("chat.emergency", null, "mention", false)]
    [InlineData("mail.new", null, "mail", false)]
    [InlineData("meeting.invited", null, "meeting", false)]
    [InlineData("meeting.reminder", null, "meeting", true)]
    [InlineData("project.task_assigned", null, "project", false)]
    [InlineData("news.published", null, "announce", false)]
    [InlineData("news.condolence", null, "announce", true)]
    [InlineData("memo.published", "high", "announce", true)]
    [InlineData("memo.mandatory", null, "announce", true)]
    [InlineData("note.shared", null, "notes", false)]
    [InlineData("note.mention", null, "mention", false)]
    [InlineData("system.hris_sync", null, "system", false)]
    [InlineData(null, null, "system", false)]
    public void Each_module_has_its_own_sound(string? type, string? priority, string module, bool urgent)
        => Assert.Equal((module, urgent), NotificationState.SoundFor(type, priority));
}
