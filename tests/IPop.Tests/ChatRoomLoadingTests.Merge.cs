using System.Net;
using IPop.Application.Chat;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// A page 1 reload (hub catch-up, reconnect) is merged into the open room, not swapped in.
public partial class ChatRoomLoadingTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    private static MessageDto[] Run(Guid roomId, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(i => Msg(roomId, $"m{i}", T0.AddMinutes(i))).ToArray();

    private static PagedResult<MessageDto> PageOf(int total, IEnumerable<MessageDto> items) => new([.. items], total, 1, 50);

    private static IEnumerable<string> Texts(Rig rig) => rig.Chat.ActiveMessages.Select(m => m.Content);

    /// The room open on its newest page (m51..m100 of `total`).
    private static async Task<(Guid Room, MessageDto[] Newest)> OpenNewest(Rig rig, int total = 100)
    {
        var room = Guid.NewGuid();
        var newest = Run(room, 51, 100);
        rig.Http.On(RoomUrl(room), () => Json(Room(room)));
        rig.Http.On(Page1Url(room), () => Json(PageOf(total, newest)));
        await rig.Chat.OpenRoomAsync(room);
        return (room, newest);
    }

    [Fact]
    public async Task Reload_keeps_the_older_rows_already_loaded_and_the_paging_cursor()
    {
        using var rig = new Rig();
        var (room, _) = await OpenNewest(rig, total: 150);
        rig.Http.On("messages?before=", () => Json(PageOf(100, Run(room, 1, 50))));
        await rig.Chat.LoadOlderMessagesAsync();
        Assert.Equal(100, rig.Chat.ActiveMessages.Count);

        await rig.Chat.LoadMessagesAsync(1);

        Assert.Equal(Enumerable.Range(1, 100).Select(i => $"m{i}"), Texts(rig));
        Assert.Equal(2, rig.Chat.MessagePage);
        Assert.True(rig.Chat.HasOlderMessages);
    }

    [Fact]
    public async Task A_message_from_the_hub_while_the_reload_is_on_its_way_stays()
    {
        using var rig = new Rig();
        var (room, newest) = await OpenNewest(rig);
        var gate = new TaskCompletionSource();
        rig.Http.OnGated(Page1Url(room), gate, () => Json(PageOf(100, newest)));   // answered without the new message

        var reload = rig.Chat.LoadMessagesAsync(1);
        rig.Chat.OnNewMessage(Msg(room, "live", T0.AddMinutes(101)));
        gate.SetResult();
        await reload;

        Assert.Equal("live", rig.Chat.ActiveMessages[^1].Content);
        Assert.Equal(51, rig.Chat.ActiveMessages.Count);
    }

    [Fact]
    public async Task An_older_page_one_answer_does_not_replace_a_newer_one()
    {
        using var rig = new Rig();
        var room = Guid.NewGuid();
        var gate = new TaskCompletionSource();
        rig.Http.On(RoomUrl(room), () => Json(Room(room)));
        rig.Http.OnGated(Page1Url(room), gate, () => Json(PageOf(1, Run(room, 1, 1))));
        var open = rig.Chat.OpenRoomAsync(room);                                        // its history answer is held

        var newer = Run(room, 1, 2);
        rig.Http.On(Page1Url(room), () => Json(PageOf(2, newer)));
        await rig.Chat.LoadMessagesAsync(1);                                           // the catch-up answers first
        gate.SetResult();
        await open;

        Assert.Equal(["m1", "m2"], Texts(rig));
    }

    [Fact]
    public async Task An_older_page_one_failure_does_not_put_a_banner_over_a_newer_answer()
    {
        using var rig = new Rig();
        var (room, newest) = await OpenNewest(rig);
        var gate = new TaskCompletionSource();
        rig.Http.OnGated(Page1Url(room), gate, Status(HttpStatusCode.InternalServerError));
        var first = rig.Chat.LoadMessagesAsync(1);
        rig.Http.On(Page1Url(room), () => Json(PageOf(100, newest)));
        await rig.Chat.LoadMessagesAsync(1);
        gate.SetResult();
        await first;

        Assert.Equal(ChatLoadError.None, rig.Chat.RoomError);
    }

    [Fact]
    public async Task Rows_in_the_reloaded_page_follow_the_server()
    {
        using var rig = new Rig();
        var (room, newest) = await OpenNewest(rig);
        var edited = newest[10] with { Content = "edited", EditedAt = T0.AddHours(3) };
        // m52 was deleted for me and m61 edited while the hub was down.
        rig.Http.On(Page1Url(room), () => Json(PageOf(99, newest.Where((_, i) => i != 1).Select(m => m.Id == edited.Id ? edited : m))));

        await rig.Chat.LoadMessagesAsync(1);

        Assert.DoesNotContain("m52", Texts(rig));
        Assert.Contains("edited", Texts(rig));
        Assert.Equal(49, rig.Chat.ActiveMessages.Count);
    }

    [Fact]
    public async Task A_delete_or_edit_from_the_hub_beats_the_older_copy_in_the_answer()
    {
        using var rig = new Rig();
        var (room, newest) = await OpenNewest(rig);
        var gate = new TaskCompletionSource();
        rig.Http.OnGated(Page1Url(room), gate, () => Json(PageOf(100, newest)));   // read before the delete and the edit

        var reload = rig.Chat.LoadMessagesAsync(1);
        rig.Chat.OnMessageDeleted(new DeletedDto(newest[0].Id, "This message was deleted"));
        rig.Chat.OnMessageEdited(newest[1] with { Content = "edited", EditedAt = T0.AddHours(3) });
        gate.SetResult();
        await reload;

        Assert.True(rig.Chat.ActiveMessages[0].IsDeleted);
        Assert.Equal("edited", rig.Chat.ActiveMessages[1].Content);
    }

    [Fact]
    public async Task Older_rows_go_when_they_no_longer_join_up_with_the_page()
    {
        using var rig = new Rig();
        var (room, _) = await OpenNewest(rig);
        // More than a page arrived while the hub was down: keeping m51..m100 would leave a hole that "load older" never fills.
        rig.Http.On(Page1Url(room), () => Json(PageOf(200, Run(room, 151, 200))));

        await rig.Chat.LoadMessagesAsync(1);

        Assert.Equal("m151", rig.Chat.ActiveMessages[0].Content);
        Assert.Equal(1, rig.Chat.MessagePage);
        Assert.True(rig.Chat.HasOlderMessages);
    }

    [Fact]
    public async Task A_hub_message_past_the_gap_does_not_count_as_joining_up()
    {
        using var rig = new Rig();
        var (room, _) = await OpenNewest(rig);
        // The hub was down while more than a page arrived (m101..m170); m150 then came live, before page 1 was asked for.
        var latest = Run(room, 121, 170);
        rig.Chat.OnNewMessage(latest[29]);
        rig.Http.On(Page1Url(room), () => Json(PageOf(170, latest)));

        await rig.Chat.LoadMessagesAsync(1);

        Assert.Equal(latest.Select(m => m.Content), Texts(rig));   // no m51..m100 with m101..m120 silently missing
        Assert.True(rig.Chat.HasOlderMessages);
    }

    [Fact]
    public async Task Older_rows_go_after_a_failed_reload_because_the_hole_may_be_on_screen_already()
    {
        using var rig = new Rig();
        var (room, _) = await OpenNewest(rig);
        rig.Http.On(Page1Url(room), Status(HttpStatusCode.InternalServerError));   // the reload after a reconnect fails
        await rig.Chat.LoadMessagesAsync(1);
        var latest = Run(room, 121, 170);                                          // m101..m120 were missed, then a page came live
        foreach (var m in latest) rig.Chat.OnNewMessage(m);
        rig.Http.On(Page1Url(room), () => Json(PageOf(170, latest)));

        await rig.Chat.RetryActiveRoomAsync();

        Assert.Equal(latest.Select(m => m.Content), Texts(rig));
    }

    [Fact]
    public async Task Older_rows_go_when_the_page_is_all_the_server_has_left()
    {
        using var rig = new Rig();
        var (room, newest) = await OpenNewest(rig);
        rig.Http.On(Page1Url(room), () => Json(PageOf(10, newest.TakeLast(10))));   // history cleared up to m90 elsewhere

        await rig.Chat.LoadMessagesAsync(1);

        Assert.Equal(10, rig.Chat.ActiveMessages.Count);
        Assert.False(rig.Chat.HasOlderMessages);
    }

    [Fact]
    public async Task Rows_painted_from_the_room_cache_are_replaced_by_page_one()
    {
        using var rig = new Rig();
        var (room, newest) = await OpenNewest(rig);
        rig.Chat.CloseActiveRoom();
        rig.Http.On(Page1Url(room), () => Json(PageOf(101, newest.Skip(1).Append(Msg(room, "m101", T0.AddMinutes(101))))));

        await rig.Chat.OpenRoomAsync(room);   // m51 is only in the cache now: it may have been deleted since

        Assert.Equal("m52", rig.Chat.ActiveMessages[0].Content);
        Assert.Equal(50, rig.Chat.ActiveMessages.Count);
    }
}
