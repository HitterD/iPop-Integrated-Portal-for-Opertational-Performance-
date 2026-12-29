using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// BIGIS 1012: a chat has one inbox row whose id never changes, so "this id was shown" hid every later message that
/// came while the PC was offline.
public class NotifierChatAlertsTests
{
    private static readonly DateTime T = new(2026, 12, 29, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Row = Guid.NewGuid();
    private readonly string url = "/chat/" + Guid.NewGuid();
    private readonly List<Guid> shown = [];
    private readonly Dictionary<string, DateTime> chats = [];

    private bool Shown(DateTime at, string type = "chat.message", string? target = null) => ChatAlerts.Shown(shown, chats, Row, type, target ?? url, at);
    private void Mark(DateTime at, string type = "chat.message") => ChatAlerts.MarkShown(shown, chats, Row, type, url, at);

    [Fact]
    public void A_new_message_in_a_chat_that_was_caught_up_before_is_new()
    {
        Mark(T);
        Assert.False(Shown(T.AddMinutes(5)));
    }

    [Fact]
    public void The_same_message_is_not_shown_twice()
    {
        Assert.False(Shown(T));
        Mark(T);
        Assert.True(Shown(T));
        Mark(T.AddMinutes(-5)); // an older one never moves it back
        Assert.True(Shown(T));
    }

    [Fact]
    public void A_live_toast_covers_the_row_of_its_message_but_not_a_later_one()
    {
        ChatAlerts.MarkRoom(chats, url.ToUpperInvariant().Replace("/CHAT/", "/chat/"), T.AddMilliseconds(300));
        Assert.True(Shown(T));
        Assert.False(Shown(T.AddSeconds(2)));
        Assert.False(Shown(T, target: "/chat/" + Guid.NewGuid()));
    }

    [Fact]
    public void An_id_kept_by_an_older_version_does_not_hide_a_chat()
    {
        shown.Add(Row);
        Assert.False(Shown(T));
    }

    [Theory]
    [InlineData("mail.new")]
    [InlineData("chat.mention")]
    [InlineData("chat.emergency")]
    public void Everything_else_still_goes_by_id(string type)
    {
        ChatAlerts.MarkRoom(chats, url, T.AddHours(1)); // a live chat says nothing about a missed mention
        Assert.False(Shown(T, type));
        Mark(T, type);
        Assert.True(Shown(T.AddMinutes(5), type));
    }

    [Fact]
    public void A_waiting_message_uses_the_open_popup_of_its_chat()
    {
        var other = Tuple.Create("chat", "/chat/" + Guid.NewGuid());
        var same = Tuple.Create("chat", url);
        Tuple<string, string>? Find(string type, string? target, params Tuple<string, string>[] open) =>
            ChatAlerts.OpenPopupOf(open, w => (w.Item1, w.Item2), type, target);

        Assert.Same(same, Find("chat.message", url, other, same));
        Assert.Null(Find("chat.message", url, other));                      // another chat: its own pop-up
        Assert.Null(Find("chat.message", url));                             // closed meanwhile
        Assert.Null(Find("chat.emergency", url, same));                     // an emergency always gets its own
        Assert.Null(Find("mail.new", null, Tuple.Create("mail", "/mail")));
    }

    [Fact]
    public void The_memory_keeps_the_newest_rooms()
    {
        for (var i = 0; i < 600; i++) ChatAlerts.MarkRoom(chats, "/chat/" + Guid.NewGuid(), T.AddMinutes(i));
        Assert.Equal(500, chats.Count);
        Assert.Equal(T.AddMinutes(100), chats.Values.Min());
    }
}
