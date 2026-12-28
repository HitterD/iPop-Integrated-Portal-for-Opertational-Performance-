using IPop.Application.Notifier;
using Xunit;

namespace IPop.Tests;

/// BIGIS 71: one chat event = one popup + one sound, whichever way it reaches the Notifier.
public class NotifierChatAlertGateTests
{
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly string Url = $"/chat/{Room}";
    private DateTime clock = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
    private ChatAlertGate Gate() => new(() => clock);

    [Fact]
    public void Mention_and_chat_toast_for_the_same_message_show_once_either_way_round()
    {
        var msg = Guid.NewGuid();
        var mentionUrl = $"{Url}?jump={msg}";
        var a = Gate();
        Assert.True(a.Allow(Url, msg, alarm: false));           // chat toast first
        Assert.False(a.Allow(mentionUrl, ChatAlertGate.MessageOf(mentionUrl), alarm: false));
        var b = Gate();
        Assert.True(b.Allow(mentionUrl, ChatAlertGate.MessageOf(mentionUrl), alarm: false)); // mention first
        Assert.False(b.Allow(Url, msg, alarm: false));
    }

    [Fact]
    public void A_retried_toast_is_not_shown_twice_but_the_next_message_is()
    {
        var g = Gate();
        var m1 = Guid.NewGuid();
        Assert.True(g.Allow(Url, m1, false));
        Assert.False(g.Allow(Url, m1, false));
        Assert.True(g.Allow(Url, Guid.NewGuid(), false));
    }

    [Fact]
    public void A_different_message_in_the_same_room_is_not_swallowed_by_a_mention()
    {
        var g = Gate();
        var mention = $"{Url}?jump={Guid.NewGuid()}";
        Assert.True(g.Allow(mention, ChatAlertGate.MessageOf(mention), false));
        Assert.True(g.Allow(Url, Guid.NewGuid(), false));
    }

    [Fact]
    public void Emergency_notification_and_emergency_chat_window_are_one_alarm()
    {
        var g = Gate();
        Assert.True(g.Allow(Url, null, alarm: true));            // the gateway notification knows no message id
        Assert.False(g.Allow(Url, Guid.NewGuid(), alarm: true)); // the chat toast of the same emergency
        Assert.True(g.Allow($"/chat/{Guid.NewGuid()}", null, alarm: true)); // another room
    }

    [Fact]
    public void The_same_message_may_show_again_after_the_window_and_other_urls_are_never_gated()
    {
        var g = Gate();
        var m = Guid.NewGuid();
        Assert.True(g.Allow(Url, m, false));
        clock += ChatAlertGate.Window + TimeSpan.FromSeconds(1);
        Assert.True(g.Allow(Url, m, false));
        Assert.True(g.Allow("/mail/123", m, false));
        Assert.True(g.Allow("/mail/123", m, false));
        Assert.True(g.Allow(null, null, false));
    }

    [Theory]
    [InlineData("/chat/0F8FAD5B-D9CB-469F-A165-70867728950E", "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("/chat/0f8fad5b-d9cb-469f-a165-70867728950e?jump=1b4e28ba-2fa1-11d2-883f-0016d3cca427", "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("/chat", null)]
    [InlineData("/mail/0f8fad5b-d9cb-469f-a165-70867728950e", null)]
    public void RoomOf(string url, string? room) => Assert.Equal(room, ChatAlertGate.RoomOf(url));
}
