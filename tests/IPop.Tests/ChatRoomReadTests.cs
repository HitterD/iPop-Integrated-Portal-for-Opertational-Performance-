using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Bunit;
using IPop.Application.Chat;
using IPop.Infrastructure.Chat;
using IPop.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests;

/// Reading a chat clears one row instead of re-reading the list (C1), and every case where one row is not enough still
/// re-reads it.
public sealed class ChatRoomReadTests : IDisposable
{
    private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly DateTime T0 = new(2026, 12, 28, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Room = Guid.NewGuid();

    private sealed class Server : HttpMessageHandler
    {
        public RoomListDto Row = Base;
        public TaskCompletionSource? Gate;
        public int Lists;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.PathAndQuery;
            if (!path.StartsWith("/api/chat/rooms?tab=")) return new(HttpStatusCode.NotFound);
            Interlocked.Increment(ref Lists);
            RoomListDto[] rows = path.Contains("tab=direct") ? [Row] : [];
            if (Gate is { } g) await g.Task;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PagedResult<RoomListDto>(rows, rows.Length, 1, 50)) };
        }
    }

    private static readonly RoomListDto Base = new(Room, "dm", null, null, "Budi", "hi", T0, 3, false, false, false, null, false, false, null);

    private readonly BunitContext _ctx = new();
    private readonly Server _server = new();
    private readonly ChatState _chat;

    public ChatRoomReadTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(_server) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(http, _ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetField("_accessToken", Priv)!.SetValue(auth, "test");
        _chat = new ChatState(auth, http);
    }

    public void Dispose() => _ctx.Dispose();

    private async Task LoadedAsync(RoomListDto row) { _server.Row = row; await _chat.LoadRoomsAsync(); _server.Lists = 0; }

    /// The reload waits 300 ms, so "none" is only known after that.
    private async Task<bool> ReReadAsync()
    {
        for (var i = 0; i < 40 && _server.Lists < 2; i++) await Task.Delay(25);
        return _server.Lists > 0;
    }

    [Fact]
    public async Task Read_to_the_end_clears_the_row_without_reading_the_list()
    {
        await LoadedAsync(Base);
        _chat.OnRoomRead(Room, T0);
        Assert.Equal(0, _chat.DirectRooms[0].UnreadCount);
        Assert.False(await ReReadAsync());
    }

    /// The page loads the archive for everyone who has one, so having archived rooms must not bring the full reads back.
    [Fact]
    public async Task The_archive_and_the_search_results_clear_their_own_row()
    {
        await LoadedAsync(Base);
        var other = Base with { Id = Guid.NewGuid() };
        typeof(ChatState).GetProperty(nameof(ChatState.ArchivedRooms))!.SetValue(_chat, new List<RoomListDto> { other });
        typeof(ChatState).GetProperty(nameof(ChatState.ArchivedTotal))!.SetValue(_chat, 1);
        typeof(ChatState).GetProperty(nameof(ChatState.RoomSearchResults))!.SetValue(_chat, new List<RoomListDto> { Base, other });
        _chat.OnRoomRead(Room, T0);
        Assert.Equal([0, 3], _chat.RoomSearchResults!.Select(r => r.UnreadCount));
        _chat.OnRoomRead(other.Id, T0);
        Assert.Equal((0, 0, 0), (_chat.DirectRooms[0].UnreadCount, _chat.ArchivedRooms[0].UnreadCount, _chat.RoomSearchResults![1].UnreadCount));
        Assert.False(await ReReadAsync());
    }

    /// The pages show IsMuted as the row has it. Any read, also of another chat, ends the mutes that ran out in every list
    /// and tells the page, without reading the list; a mute still running or for ever stays.
    [Theory]
    [InlineData(-5, false)]
    [InlineData(5, true)]
    [InlineData(null, true)]
    public async Task A_mute_that_ran_out_while_the_page_is_open_ends_with_the_next_read(int? endsInMinutes, bool stillMuted)
    {
        await LoadedAsync(Base with { UnreadCount = 0 });
        var muted = Base with { Id = Guid.NewGuid(), IsMuted = true, MuteExpiresAt = endsInMinutes is { } m ? DateTime.UtcNow.AddMinutes(m) : null };
        _chat.DirectRooms.Add(muted);
        _chat.GroupRooms.Add(muted with { Id = Guid.NewGuid() });
        typeof(ChatState).GetProperty(nameof(ChatState.ArchivedRooms))!.SetValue(_chat, new List<RoomListDto> { muted with { Id = Guid.NewGuid() } });
        typeof(ChatState).GetProperty(nameof(ChatState.RoomSearchResults))!.SetValue(_chat, new List<RoomListDto> { muted });
        var told = 0;
        _chat.RoomListChanged += () => told++;

        _chat.OnRoomRead(Room, T0);

        Assert.All([_chat.DirectRooms[1], _chat.GroupRooms[0], _chat.ArchivedRooms[0], _chat.RoomSearchResults![0]],
            r => Assert.Equal((stillMuted, stillMuted ? muted.MuteExpiresAt : null), (r.IsMuted, r.MuteExpiresAt)));
        Assert.Equal(stillMuted ? 0 : 1, told);
        Assert.False(await ReReadAsync());
    }

    public static TheoryData<string> NeedsTheServer => new() { "newer message", "mention", "unknown room" };

    [Theory, MemberData(nameof(NeedsTheServer))]
    public async Task What_one_row_cannot_answer_reads_the_list_again(string why)
    {
        await LoadedAsync(why switch { "newer message" => Base with { LastMessageAt = T0.AddSeconds(5) }, "mention" => Base with { HasUnreadMention = true }, _ => Base });
        _chat.OnRoomRead(why == "unknown room" ? Guid.NewGuid() : Room, T0);
        Assert.True(await ReReadAsync(), why);
    }

    /// The server counted before the read was saved and answers after the push: the old count must not stay.
    [Fact]
    public async Task A_read_that_lands_while_the_list_is_on_its_way_wins()
    {
        _server.Gate = new TaskCompletionSource();
        var load = _chat.LoadRoomsAsync();
        _chat.OnRoomRead(Room, T0);
        _server.Row = Base with { UnreadCount = 0 };
        _server.Gate.SetResult();
        await load;
        for (var i = 0; i < 60 && _chat.DirectRooms[0].UnreadCount != 0; i++) await Task.Delay(25);
        Assert.Equal(0, _chat.DirectRooms[0].UnreadCount);
    }

    /// Two hubs, no order between them: "read" can overtake the message it covers.
    [Fact]
    public async Task A_message_already_read_elsewhere_does_not_stay_counted()
    {
        await LoadedAsync(Base with { UnreadCount = 0 });
        var at = T0.AddMinutes(1);
        _chat.OnRoomRead(Room, at);
        _chat.OnNewMessage(new MessageDto(Guid.NewGuid(), Room, Guid.NewGuid(), "Budi", "", "text", "late", at.AddTicks(7), null, false, null, null, null, null,
            0, null, [], [], [], false, Guid.NewGuid()));
        for (var i = 0; i < 60 && _chat.DirectRooms[0].UnreadCount != 0; i++) await Task.Delay(25);
        Assert.Equal(0, _chat.DirectRooms[0].UnreadCount);
    }

    // ── Server ──

    [Fact]
    public async Task Only_the_asked_rooms_come_back_of_both_kinds_and_never_someone_elses()
    {
        using var t = new TestDb();
        var me = t.AddUser("M1"); var other = t.AddUser("O1");
        var dm = t.AddRoom("dm"); var group = t.AddRoom("group"); var second = t.AddRoom("group"); var foreign = t.AddRoom("group");
        foreach (var r in new[] { dm, group, second }) t.AddMember(r.Id, me.Id);
        foreach (var r in new[] { dm, group, foreign }) t.AddMember(r.Id, other.Id);
        t.AddMessage(dm.Id, other.Id); t.AddMessage(group.Id, other.Id); t.AddMessage(foreign.Id, other.Id);

        var got = (await new ChatService(t.Verify()).GetRoomsAsync(me.Id, RoomTab.Direct, 1, 50, default, [dm.Id, group.Id, foreign.Id])).Items;

        Assert.Equal(new[] { dm.Id, group.Id }.Order(), got.Select(r => r.Id).Order());
        Assert.All(got, r => Assert.Equal(1, r.UnreadCount));
        Assert.Equal(other.Id, got.Single(r => r.Id == dm.Id).RecipientUserId);
    }

    [Fact]
    public async Task An_ended_mute_shows_as_unmuted_and_reading_the_list_writes_nothing()
    {
        using var t = new TestDb();
        var me = t.AddUser("M1"); var room = t.AddRoom("group");
        t.AddMember(room.Id, me.Id);
        var ended = DateTime.UtcNow.AddMinutes(-5);
        t.AddSettings(me.Id, room.Id, s => { s.IsMuted = true; s.MuteExpiresAt = ended; });

        var row = Assert.Single((await new ChatService(t.Verify()).GetRoomsAsync(me.Id, RoomTab.Groups, 1, 50, default)).Items);

        Assert.False(row.IsMuted);
        Assert.Null(row.MuteExpiresAt);
        Assert.True(t.Verify().ChatRoomUserSettings.AsNoTracking().Single().IsMuted); // untouched: a snooze landing meanwhile cannot be wiped
    }
}
