using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Bunit;
using IPop.Application.Chat;
using IPop.Web.Services;
using Xunit;

namespace IPop.Tests;

/// A presence push that lands while a list is being read, before the answer is installed. The order is forced: the server
/// builds its answer (the old status), the push arrives, then the answer is handed to the client. The server never pushes
/// the same status twice, so what is lost here stays wrong until the next change or a reload.
public sealed class ChatPresenceDuringLoadTests : IDisposable
{
    private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly Guid Room = Guid.NewGuid(), Partner = Guid.NewGuid(), Stranger = Guid.NewGuid();

    private sealed class Server : HttpMessageHandler
    {
        /// What the server holds now; an answer carries what it held when the request came in.
        public string Status = "off";
        public string? BackOn;
        public readonly List<string> Asked = [];
        private readonly List<(string Path, Action Push)> _whileReading = [];

        public void WhileReading(string path, Action push) => _whileReading.Add((path, push));

        private RoomListDto Row(string type = "dm") => new(Room, type, null, null, "Budi", "hi", DateTime.UtcNow, 0, false, false, false,
            Status, false, false, null, RecipientUserId: Partner) { BackOn = BackOn };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.PathAndQuery;
            Asked.Add(path);
            object? body = path switch
            {
                _ when path.StartsWith("/api/chat/rooms?tab=direct&page=2") => new PagedResult<RoomListDto>([Row() with { Id = Room }], 51, 2, 50),
                _ when path.StartsWith("/api/chat/rooms?tab=direct") => new PagedResult<RoomListDto>([Row()], 1, 1, 50),
                _ when path.StartsWith("/api/chat/rooms?tab=groups") => new PagedResult<RoomListDto>([], 0, 1, 50),
                _ when path.StartsWith("/api/chat/rooms/search") => new PagedResult<RoomListDto>([Row()], 1, 1, 50),
                _ when path.StartsWith("/api/chat/rooms/archived") => new PagedResult<RoomListDto>([Row()], 1, 1, 50),
                _ when path == $"/api/chat/rooms/{Room}" => new ChatRoomDto(Room, "dm", "Room", null, 2, Status == "on" ? 1 : 0,
                    [new MemberDto(Partner, "", "Budi", "member", Status, BackOn: BackOn)], "member", []),
                _ => null,
            };
            var answer = body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) };
            var i = _whileReading.FindIndex(w => path.StartsWith(w.Path));
            if (i >= 0)
            {
                var push = _whileReading[i].Push;
                _whileReading.RemoveAt(i);
                push();
            }
            return Task.FromResult(answer);
        }
    }

    private readonly BunitContext _ctx = new();
    private readonly Server _server = new();
    private readonly HttpClient _http;
    private readonly ChatState _chat;

    public ChatPresenceDuringLoadTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _http = new HttpClient(_server) { BaseAddress = new Uri("http://localhost/") };
        var auth = new AuthState(_http, _ctx.JSInterop.JSRuntime);
        typeof(AuthState).GetField("_accessToken", Priv)!.SetValue(auth, "test");
        _chat = new ChatState(auth, _http);
    }

    public void Dispose()
    {
        _http.Dispose();
        _ctx.Dispose();
    }

    /// The server saves a status before it pushes it, so every later answer carries it.
    private void Push(string status, Guid? user = null)
    {
        if (user is null) _server.Status = status;
        typeof(ChatState).GetMethod("OnPresenceChanged", Priv)!.Invoke(_chat, [user ?? Partner, status]);
    }

    private void OpenTheRoom() => typeof(ChatState).GetProperty(nameof(ChatState.ActiveRoomId))!.SetValue(_chat, Room);

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
    }

    [Fact]
    public async Task First_load_keeps_a_push_that_arrived_before_the_list_was_installed()
    {
        _server.WhileReading("/api/chat/rooms?tab=direct", () => Push("on"));

        await _chat.LoadRoomsAsync();

        Assert.Equal("on", Assert.Single(_chat.DirectRooms).PresenceStatus);
        Assert.Equal(2, _server.Asked.Count);   // direct + groups, no extra read
    }

    [Fact]
    public async Task Reload_does_not_put_the_older_status_back_over_the_pushed_one()
    {
        await _chat.LoadRoomsAsync();
        _server.WhileReading("/api/chat/rooms?tab=direct", () => Push("busy"));

        await _chat.LoadRoomsAsync();

        Assert.Equal("busy", Assert.Single(_chat.DirectRooms).PresenceStatus);
    }

    [Fact]
    public async Task The_newest_push_wins()
    {
        _server.WhileReading("/api/chat/rooms?tab=direct", () => { Push("on"); Push("away"); });

        await _chat.LoadRoomsAsync();

        Assert.Equal("away", Assert.Single(_chat.DirectRooms).PresenceStatus);
    }

    [Fact]
    public async Task A_push_older_than_the_read_never_overrides_the_answer()
    {
        _server.WhileReading("/api/chat/rooms?tab=direct", () => Push("on"));
        await _chat.LoadRoomsAsync();
        // Changed again with no push reaching this tab (hub down): the next read is the truth.
        _server.Status = "away";

        await _chat.LoadRoomsAsync();

        Assert.Equal("away", Assert.Single(_chat.DirectRooms).PresenceStatus);
    }

    /// A read that is still out must not make a later read forget what it already knows.
    [Fact]
    public async Task A_read_started_after_the_push_takes_the_server_answer_while_an_older_read_is_still_out()
    {
        Task? later = null;
        _server.WhileReading("/api/chat/rooms/search", () =>
        {
            Push("on");
            _server.Status = "away";   // no push for this one
            later = _chat.LoadRoomsAsync();
        });

        await _chat.SearchRoomsAsync("Budi");
        await later!;

        Assert.Equal("away", Assert.Single(_chat.DirectRooms).PresenceStatus);
        Assert.Equal("on", Assert.Single(_chat.RoomSearchResults!).PresenceStatus);
    }

    [Fact]
    public async Task Going_on_leave_during_the_load_also_brings_the_back_on_day()
    {
        _server.WhileReading("/api/chat/rooms?tab=direct", () => { _server.BackOn = "2027-01-04"; Push("leave"); });

        await _chat.LoadRoomsAsync();
        Assert.Equal("leave", Assert.Single(_chat.DirectRooms).PresenceStatus);

        await Until(() => _chat.DirectRooms[0].BackOn is not null);
        Assert.Equal("2027-01-04", _chat.DirectRooms[0].BackOn);
    }

    [Fact]
    public async Task Coming_back_from_leave_during_the_load_drops_the_back_on_day()
    {
        _server.Status = "leave";
        _server.BackOn = "2027-01-04";
        _server.WhileReading("/api/chat/rooms?tab=direct", () => { _server.BackOn = null; Push("on"); });

        await _chat.LoadRoomsAsync();

        var row = Assert.Single(_chat.DirectRooms);
        Assert.Equal(("on", null), (row.PresenceStatus, row.BackOn));
    }

    [Fact]
    public async Task Open_room_members_and_online_count_keep_the_push()
    {
        OpenTheRoom();
        _server.WhileReading($"/api/chat/rooms/{Room}", () => Push("on"));

        await _chat.LoadActiveRoomAsync();

        Assert.Equal("on", Assert.Single(_chat.ActiveRoom!.Members).PresenceStatus);
        Assert.Equal(1, _chat.ActiveRoom.OnlineCount);
    }

    [Fact]
    public async Task Open_room_member_going_on_leave_during_the_load_brings_the_day_with_one_more_read()
    {
        OpenTheRoom();
        _server.WhileReading($"/api/chat/rooms/{Room}", () => { _server.BackOn = "2027-01-04"; Push("leave"); });

        await _chat.LoadActiveRoomAsync();
        await Until(() => _chat.ActiveRoom!.Members[0].BackOn is not null);

        Assert.Equal("2027-01-04", _chat.ActiveRoom!.Members[0].BackOn);
        Assert.Equal(2, _server.Asked.Count(p => p == $"/api/chat/rooms/{Room}"));
    }

    [Fact]
    public async Task Search_results_keep_the_push()
    {
        _server.WhileReading("/api/chat/rooms/search", () => Push("on"));

        await _chat.SearchRoomsAsync("Budi");

        Assert.Equal("on", Assert.Single(_chat.RoomSearchResults!).PresenceStatus);
    }

    [Fact]
    public async Task Archived_rooms_keep_the_push()
    {
        _server.WhileReading("/api/chat/rooms/archived", () => Push("on"));

        await _chat.LoadArchivedRoomsAsync();

        Assert.Equal("on", Assert.Single(_chat.ArchivedRooms).PresenceStatus);
    }

    [Fact]
    public async Task A_further_page_keeps_the_push()
    {
        _server.WhileReading("/api/chat/rooms?tab=direct&page=2", () => Push("on"));

        await _chat.LoadMoreDirectRoomsAsync();   // nothing loaded before it: only the new page's row

        Assert.Equal("on", Assert.Single(_chat.DirectRooms).PresenceStatus);
    }

    /// Pushes are about anybody in the company: they are kept only while a read is out.
    [Fact]
    public async Task Nothing_is_kept_once_no_read_is_out()
    {
        Push("on", Stranger);
        _server.WhileReading("/api/chat/rooms?tab=direct", () => Push("away", Stranger));
        _server.WhileReading("/api/chat/rooms/search", () => throw new HttpRequestException("down"));

        await _chat.LoadRoomsAsync();
        await _chat.SearchRoomsAsync("Budi");
        Push("busy", Stranger);

        var kept = typeof(ChatState).GetField("_pushedPresence", Priv)!.GetValue(_chat);
        Assert.Empty((System.Collections.IDictionary)kept!);
    }
}
