using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Chat;
using IPop.Application.Notifications;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// Important only, Hide content and the "long" sound in the web app (W2).
public partial class NotificationChatPopupTests
{
    private sealed class Focus
    {
        public bool Important { get; init; }
        public bool Hide { get; init; }
        public bool FailPass { get; set; }
        public HashSet<Guid> Leaders { get; } = [];
        public List<string> Asked { get; } = [];

        public async Task<Harness> StartAsync()
        {
            var h = await Harness.CreateAsync();
            h.Api.Other = (_, path) =>
            {
                if (path == "/api/notifications/v1/preferences/focus")
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { importantOnly = Important, hideContent = Hide, hideContentAvailable = Hide, tagFilter = Array.Empty<string>() }) };
                if (!path.StartsWith("/api/notifications/v1/preferences/focus/pass?senderId=")) return null;
                Asked.Add(path);
                if (FailPass) return new(HttpStatusCode.InternalServerError);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { pass = Leaders.Contains(Guid.Parse(path.Split('=')[1])) }) };
            };
            await h.Notifs.LoadFocusAsync();
            return h;
        }
    }

    private static async Task Say(Harness h, RoomListDto room, Guid sender, string text = "Hello")
    {
        h.Notifs.ShowChatMessage(new IncomingChatMessage(MakeMsg(room.Id, sender, content: text), room, false, false, false), "/mail");
        await h.Notifs.PendingChatPopup;
    }

    private static string CardText(Harness h) => h.Notifs.ChatPopups.Single().Messages[^1].Text;

    [Fact]
    public async Task ImportantOnly_a_direct_message_pops_up_only_from_a_leader_or_VIP()
    {
        var boss = Guid.NewGuid();
        var focus = new Focus { Important = true };
        focus.Leaders.Add(boss);
        await using var h = await focus.StartAsync();
        var dm = MakeRoom(Guid.NewGuid(), "Rina", "dm");

        await Say(h, dm, Guid.NewGuid());
        Assert.Empty(h.Notifs.ChatPopups);
        await Say(h, MakeRoom(Guid.NewGuid()), boss);   // a group waits in Chat, whoever wrote
        Assert.Empty(h.Notifs.ChatPopups);
        Assert.Single(focus.Asked);

        await Say(h, dm, boss, "Call me");
        await Say(h, dm, boss, "Now please");
        Assert.Equal("Now please", CardText(h));
        Assert.Equal(2, focus.Asked.Count);   // once per person

        h.Notifs.OnFocusChangedElsewhere();
        await Say(h, dm, boss);
        Assert.Equal(3, focus.Asked.Count);
    }

    [Fact]
    public async Task ImportantOnly_a_mention_still_pops_up_and_an_unanswered_question_shows_the_card()
    {
        var focus = new Focus { Important = true, FailPass = true };
        await using var h = await focus.StartAsync();

        h.Notifs.OnNotificationReceived(MakeChatDelivery(Guid.NewGuid()));
        Assert.Single(h.Notifs.ChatPopups);

        var dm = MakeRoom(Guid.NewGuid(), "Rina", "dm");
        var sender = Guid.NewGuid();
        await Say(h, dm, sender);
        Assert.Contains(h.Notifs.ChatPopups, p => p.RoomId == dm.Id);
        await Say(h, dm, sender);
        Assert.Equal(2, focus.Asked.Count);   // the failed answer was not kept
    }

    [Fact]
    public async Task Without_ImportantOnly_nothing_is_asked()
    {
        var focus = new Focus();
        await using var h = await focus.StartAsync();
        await Say(h, MakeRoom(Guid.NewGuid()), Guid.NewGuid());
        Assert.Single(h.Notifs.ChatPopups);
        Assert.Empty(focus.Asked);
    }

    [Fact]
    public async Task HideContent_the_card_and_the_banner_say_who_not_what_except_an_emergency()
    {
        await using var h = await new Focus { Hide = true }.StartAsync();
        await Say(h, MakeRoom(Guid.NewGuid(), "Rina", "dm"), Guid.NewGuid(), "Salary letter is ready");
        Assert.Equal("New message", CardText(h));

        h.Notifs.DismissChatPopup(h.Notifs.ChatPopups.Single().RoomId);
        h.Notifs.OnNotificationReceived(MakeChatDelivery(Guid.NewGuid()) with { HideContent = true });
        Assert.Equal("New message", CardText(h));

        h.Notifs.DismissChatPopup(h.Notifs.ChatPopups.Single().RoomId);
        h.Notifs.OnNotificationReceived(MakeChatDelivery(Guid.NewGuid(), "chat.emergency", "EMERGENCY in Finance", "Leave the building") with { HideContent = true });
        Assert.Contains("Leave the building", CardText(h));

        h.Notifs.OnNotificationReceived(new NotificationDeliveryState(Guid.NewGuid(), MeUserId, "delivered", "signalr", 1, DateTime.UtcNow,
            null, null, "Label printer prints blank labels", "Which roll is loaded?", "ticket.message_created", "normal", "/tickets/1", HideContent: true));
        var banner = h.Notifs.ActiveBanners.Single().Item;
        Assert.Equal(("iDesk", "New update"), (banner.Title, banner.Body));
    }

    [Theory]
    [InlineData("long", 3)]
    [InlineData("normal", 2)]
    [InlineData(null, 2)]
    public async Task An_URGENT_mail_is_heard_longer(string? sound, int arguments)
    {
        await using var h = await Harness.CreateAsync();
        h.Notifs.OnNotificationReceived(new NotificationDeliveryState(Guid.NewGuid(), MeUserId, "delivered", "signalr", 1, DateTime.UtcNow,
            null, null, "Dimas", "Boiler alarm", "mail.new", "normal", "/mail?mailId=1", Sound: sound));
        await h.Notifs.PendingSound;
        var played = Assert.Single(h.Ctx.JSInterop.Invocations["ipopSound.playFor"]);
        Assert.Equal("mail", played.Arguments[0]);
        Assert.Equal(arguments, played.Arguments.Count);
        if (sound == "long") Assert.Equal(true, played.Arguments[2]);
    }
}
