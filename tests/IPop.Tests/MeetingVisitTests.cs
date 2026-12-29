using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using IPop.Application.MeetingRooms;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// A reload offers the way back in, another meeting asks before it takes over, a lost connection is shown, Unmute is per visit.
[Collection("AvatarPhotos")]
public class MeetingVisitTests
{
    private static readonly Guid Me = Guid.Parse("11111111-2222-4333-8444-555555555555"), Meeting = Guid.Parse("77777777-7777-4777-8777-777777777777");

    private sealed class Api : HttpMessageHandler
    {
        public string State { get; set; } = MeetingLinkState.Ready;
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            lock (Paths) Paths.Add(path);
            object? body = path.EndsWith("/open") ? new MeetingLinkDto(Meeting, "", "kalosi", "Kalosi", "Sync", DateTime.UtcNow, DateTime.UtcNow.AddHours(1), Me, "Me", State, DateTime.UtcNow, [], 1, 20, false)
                : path.EndsWith("/join") ? Room("toraja", "Toraja") : null;
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json") });
        }
    }

    private static MeetingRoomJoinDto Room(string key, string name) => new(key, name, $"hall-{key}-{Meeting:N}", "ws://localhost:1", "t", true, Me.ToString());

    private sealed record Kit(BunitContext Ctx, MeetingRoomState Rooms, ToastService Toasts, ConfirmService Confirm, Api Api) : IDisposable { public void Dispose() => Ctx.Dispose(); }

    private static Kit Make(string? saved = null, bool reloaded = true)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<string?>("sessionStorage.getItem", _ => true).SetResult(saved);
        ctx.JSInterop.Setup<bool>("ipopRooms.reloaded").SetResult(reloaded);
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetResult(true);
        var api = new Api();
        var http = new HttpClient(api) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        var calls = new CallState(auth, http, js);
        var (toasts, confirm) = (new ToastService(), new ConfirmService());
        var rooms = new MeetingRoomState(auth, js, calls, toasts);
        ctx.Services.AddSingleton(auth).AddSingleton(calls).AddSingleton(http).AddSingleton(new PhoneState(js)).AddSingleton(toasts).AddSingleton(confirm).AddSingleton(rooms);
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return new Kit(ctx, rooms, toasts, confirm, api);
    }

    private static string Saved => JsonSerializer.Serialize(new MeetingRoomState.Visit("toraja", "Toraja", Meeting, Me.ToString()));

    [Fact]
    public async Task After_a_reload_Rejoin_goes_straight_back_into_the_same_meeting()
    {
        using var k = Make(Saved);
        var cut = k.Ctx.Render<MeetingRoomOverlay>();
        cut.WaitForAssertion(() => Assert.Equal(("You left Toraja when the page reloaded.", "Rejoin"), (k.Toasts.Active.Single().Message, k.Toasts.Active.Single().UndoLabel)));
        await cut.InvokeAsync(() => k.Toasts.RunUndoAsync(k.Toasts.Active.Single().Id));
        Assert.Equal("Toraja", k.Rooms.Room?.Name);
        Assert.Contains($"/api/meeting-rooms/meetings/{Meeting}/join", k.Api.Paths);
        var kept = k.Ctx.JSInterop.Invocations["sessionStorage.setItem"].Last();
        Assert.Contains(Meeting.ToString(), (string)kept.Arguments[1]!);
    }

    [Theory]
    [InlineData(null, "ready")]
    [InlineData("not json", "ready")]
    [InlineData("saved", "ended")]
    public async Task Nothing_is_offered_without_a_meeting_that_is_still_open(string? saved, string state)
    {
        using var k = Make(saved == "saved" ? Saved : saved);
        k.Api.State = state;
        Assert.Null(await k.Rooms.LostVisitAsync());
    }

    [Fact]
    public async Task A_duplicated_tab_offers_nothing_so_the_first_one_stays_in()
    {
        using var k = Make(Saved, reloaded: false);
        Assert.Null(await k.Rooms.LostVisitAsync());
        Assert.Empty(k.Api.Paths);
        Assert.Single(k.Ctx.JSInterop.Invocations["sessionStorage.removeItem"]);   // a later reload of this tab offers nothing either
    }

    [Fact]
    public async Task A_page_that_asked_already_joins_without_asking_twice_and_the_next_room_asks_again()
    {
        using var k = Make();
        var asked = 0;
        k.Rooms.ConfirmLeave = _ => { asked++; return Task.FromResult(true); };
        k.Rooms.SetForTest(Room("kalosi", "Kalosi"));
        Assert.True(await k.Rooms.AgreeToLeaveAsync("toraja"));
        Assert.Null((await k.Rooms.JoinAsync("toraja")).Error);
        Assert.Equal(1, asked);
        Assert.True(await k.Rooms.AgreeToLeaveAsync("robusta"));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task Agreeing_to_one_room_never_counts_for_another()
    {
        using var k = Make();
        var asked = 0;
        k.Rooms.ConfirmLeave = _ => Task.FromResult(++asked == 1);   // yes to Toraja, no to the next
        k.Rooms.SetForTest(Room("kalosi", "Kalosi"));
        Assert.True(await k.Rooms.AgreeToLeaveAsync("toraja"));
        Assert.Equal("stay", (await k.Rooms.JoinAsync("robusta")).Error);
        Assert.Equal(2, asked);
        Assert.Equal("kalosi", k.Rooms.Room?.Key);
        Assert.Equal("stay", (await k.Rooms.JoinAsync("toraja")).Error);   // and the first yes is used up
    }

    [Fact]
    public async Task Leaving_on_purpose_forgets_the_meeting()
    {
        using var k = Make();
        k.Rooms.SetForTest(Room("kalosi", "Kalosi"));
        await k.Rooms.LeaveAsync();
        Assert.Single(k.Ctx.JSInterop.Invocations["sessionStorage.removeItem"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_meeting_asks_before_it_takes_me_out_of_this_one(bool leave)
    {
        using var k = Make();
        var cut = k.Ctx.Render<MeetingRoomOverlay>();
        await cut.InvokeAsync(() => k.Rooms.SetForTest(Room("kalosi", "Kalosi")));
        var join = cut.InvokeAsync(() => k.Rooms.JoinAsync("toraja"));
        cut.WaitForAssertion(() => Assert.Equal("Leave Kalosi?", k.Confirm.Current?.Title));
        Assert.DoesNotContain(k.Api.Paths, p => p.EndsWith("/toraja/join"));
        await cut.InvokeAsync(() => k.Confirm.Resolve(leave));
        await join;
        Assert.Equal(leave ? "Toraja" : "Kalosi", k.Rooms.Room?.Name);
    }

    [Fact]
    public async Task A_lost_connection_shows_until_it_is_back()
    {
        using var k = Make();
        var cut = k.Ctx.Render<MeetingRoomOverlay>();
        await cut.InvokeAsync(() => k.Rooms.SetForTest(Room("kalosi", "Kalosi")));
        Assert.Empty(cut.FindAll(".mr-reconn"));
        await cut.InvokeAsync(() => k.Rooms.OnRoomState("reconnecting"));
        Assert.Contains("Reconnecting…", cut.Find(".mr-top .mr-reconn").TextContent);
        await cut.InvokeAsync(() => k.Rooms.OnRoomState("connected"));
        Assert.Empty(cut.FindAll(".mr-reconn"));
    }

    [Fact]
    public async Task A_microphone_question_left_open_does_not_block_Unmute_in_the_next_meeting()
    {
        using var k = Make();
        var asked = k.Ctx.JSInterop.Setup<bool>("ipopRooms.setMic", _ => true);   // the browser's question: no answer yet
        k.Rooms.SetForTest(Room("kalosi", "Kalosi"));
        var first = k.Rooms.ToggleMicAsync();
        await k.Rooms.LeaveAsync();
        k.Rooms.SetForTest(Room("toraja", "Toraja"));
        var second = k.Rooms.ToggleMicAsync();
        Assert.Equal(2, k.Ctx.JSInterop.Invocations["ipopRooms.setMic"].Count);
        asked.SetResult(true);
        await Task.WhenAll(first, second);
        Assert.True(k.Rooms.MicOn);
    }

    [Fact]
    public void Before_the_microphone_is_allowed_the_lists_say_default_and_not_a_made_up_name()
    {
        var panel = new AudioPanel([new("", "Microphone 1")], [new("", "Speaker 1")]);
        Assert.Equal(("Default microphone", "Not allowed yet"), (panel.MicrophoneRows().Single().Title, panel.MicrophoneRows().Single().Sub));
        Assert.Equal("Default speaker", panel.SpeakerRows().Single().Title);
        Assert.Equal("Microphone 1", new AudioPanel([new("a", "Microphone 1")], []).MicrophoneRows().Single().Title);   // a real id without a name
    }
}
