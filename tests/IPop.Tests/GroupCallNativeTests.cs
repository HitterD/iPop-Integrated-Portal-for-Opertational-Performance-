using System.Net;
using System.Reflection;
using System.Text.Json;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Services;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// Group / ad-hoc (LiveKit) calls tell the native Android app about the call like 1:1 calls do
/// (ipopNative.callStarted once per call, callEnded after the media is closed), so the phone gets call mode
/// and the volume keys follow the call stream. Scheduled meetings (CallState.Meeting.cs) too.
/// ipopNative is stubbed through bUnit's JS interop.
public class GroupCallNativeTests
{
    private static readonly Guid CallId = Guid.NewGuid();
    private static readonly Guid ChatId = Guid.NewGuid();

    private static CallRoomDto Room(string kind = CallKind.Group, string status = CallStatus.Active, bool media = true) =>
        new(CallId, kind, status, null, Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow, null, null, [],
            media ? "wss://lk" : null, media ? "tok" : null, kind == CallKind.Group ? ChatId : null,
            kind == CallKind.Group ? "Team ICT" : null);

    [Fact]
    public async Task Join_starts_call_mode_once_and_leave_ends_it_after_the_media()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);

        Assert.NotNull(await calls.StartGroupAsync(ChatId));
        Assert.Equal("Team ICT", Assert.Single(Invocations(ctx, "ipopNative.callStarted")).Arguments[0]);
        Assert.Empty(Invocations(ctx, "ipopNative.callEnded"));

        await calls.EndCurrentAsync();
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));
        var order = ctx.JSInterop.Invocations.Select(i => i.Identifier).ToList();
        Assert.True(order.IndexOf("ipopGroupCall.leave") < order.IndexOf("ipopNative.callEnded"), "media must close before callEnded");
        Assert.Single(Invocations(ctx, "ipopNative.callStarted"));
    }

    [Fact]
    public async Task Media_that_fails_to_connect_never_starts_call_mode()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(false);

        await calls.StartGroupAsync(ChatId);
        Assert.Equal("failed", calls.WebRtcState);
        Assert.Empty(Invocations(ctx, "ipopNative.callStarted"));
    }

    [Fact]
    public async Task Rejoin_of_the_same_call_does_not_start_call_mode_again()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await calls.StartGroupAsync(ChatId);

        await Private(calls, "RejoinGroupAsync", Room());
        Assert.Equal(2, Invocations(ctx, "ipopGroupCall.join").Count);
        Assert.Single(Invocations(ctx, "ipopNative.callStarted"));
        Assert.Empty(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Fact]
    public async Task Rejoin_after_a_page_reload_puts_the_app_back_in_call_mode()
    {
        using var ctx = Context(out var calls);   // fresh CallState = reloaded page
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await Private(calls, "RejoinGroupAsync", Room());
        Assert.Single(Invocations(ctx, "ipopNative.callStarted"));
    }

    [Fact]
    public async Task Rejoin_refused_by_the_server_ends_the_call_and_call_mode()
    {
        using var ctx = Context(out var calls, joinOk: false);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await calls.StartGroupAsync(ChatId);

        await Private(calls, "RejoinGroupAsync", Room());
        Assert.Null(calls.Current);
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Fact]
    public async Task Server_ending_the_group_call_ends_call_mode()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await calls.StartGroupAsync(ChatId);

        await Private(calls, "HandleGroupRoomAsync", Room(status: CallStatus.Ended));
        Assert.Null(calls.Current);
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Fact]
    public async Task Upgrade_1to1_to_LiveKit_keeps_the_one_callStarted()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await Private(calls, "NativeCallStartedAsync", Room(CallKind.User, media: false), "Ani");   // the 1:1 call went live

        await Private(calls, "UpgradeToLiveKitAsync", Room(CallKind.AdHoc));
        Assert.Equal(CallKind.AdHoc, calls.Current?.Kind);
        Assert.Single(Invocations(ctx, "ipopNative.callStarted"));
        Assert.Empty(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Fact]
    public async Task Upgrade_that_cannot_join_LiveKit_ends_call_mode()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(false);
        await Private(calls, "NativeCallStartedAsync", Room(CallKind.User, media: false), "Ani");

        await Private(calls, "UpgradeToLiveKitAsync", Room(CallKind.AdHoc));
        Assert.Equal("failed", calls.WebRtcState);
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Fact]
    public async Task Missing_ipopNative_in_a_browser_never_breaks_join_or_leave()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        ctx.JSInterop.SetupVoid("ipopNative.callStarted").SetException(new JSException("ipopNative is not defined"));
        ctx.JSInterop.SetupVoid("ipopNative.callEnded").SetException(new JSException("ipopNative is not defined"));

        Assert.NotNull(await calls.StartGroupAsync(ChatId));
        Assert.Equal(CallId, calls.Current?.Id);
        await calls.EndCurrentAsync();
        Assert.Null(calls.Current);
    }

    // ── scheduled meetings (JoinMeetingAsync: Join on Scheduled / meeting details / /meet/{room}) ──

    private static readonly Guid MeetingId = Guid.NewGuid();

    [Fact]
    public async Task Meeting_join_starts_call_mode_and_leave_ends_it_after_the_media()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);

        Assert.True(await calls.JoinMeetingAsync("weekly-ict"));
        Assert.True(calls.IsMeeting);
        Assert.Equal("Weekly ICT", Assert.Single(Invocations(ctx, "ipopNative.callStarted")).Arguments[0]);

        await calls.EndCurrentAsync();
        Assert.Null(calls.Current);
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));
        var order = ctx.JSInterop.Invocations.Select(i => i.Identifier).ToList();
        Assert.True(order.IndexOf("ipopGroupCall.leave") < order.IndexOf("ipopNative.callEnded"), "media must close before callEnded");
    }

    [Fact]
    public async Task Meeting_media_that_fails_never_starts_call_mode()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(false);

        Assert.False(await calls.JoinMeetingAsync("weekly-ict"));
        await calls.EndCurrentAsync();
        Assert.Empty(Invocations(ctx, "ipopNative.callStarted"));
        Assert.Empty(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_server_hears_that_I_am_in_the_meeting_only_when_the_media_connected(bool connected)
    {
        var posts = new List<string>();
        using var ctx = Context(out var calls, posts: posts);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(connected);
        await calls.JoinMeetingAsync("weekly-ict");
        Assert.Equal(connected, posts.Contains($"/api/meeting-rooms/meetings/{MeetingId}/entered"));
    }

    [Fact]
    public async Task Meeting_closed_by_the_server_ends_call_mode_once()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        await calls.JoinMeetingAsync("weekly-ict");

        calls.OnGroupConnectionState("disconnected");   // LiveKit room closed / removed: meetings do not reconnect
        Assert.Equal("failed", calls.WebRtcState);
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));

        await calls.EndCurrentAsync();   // the user closes the failed meeting: no second callEnded
        Assert.Single(Invocations(ctx, "ipopNative.callEnded"));
    }

    [Fact]
    public async Task Meeting_without_ipopNative_joins_and_leaves()
    {
        using var ctx = Context(out var calls);
        ctx.JSInterop.Setup<bool>("ipopGroupCall.join", _ => true).SetResult(true);
        ctx.JSInterop.SetupVoid("ipopNative.callStarted").SetException(new JSException("ipopNative is not defined"));
        ctx.JSInterop.SetupVoid("ipopNative.callEnded").SetException(new JSException("ipopNative is not defined"));

        Assert.True(await calls.JoinMeetingAsync("weekly-ict"));
        await calls.EndCurrentAsync();
        Assert.Null(calls.Current);
    }

    private static IReadOnlyList<JSRuntimeInvocation> Invocations(BunitContext ctx, string id) => ctx.JSInterop.Invocations[id];

    private static async Task Private(CallState calls, string method, params object[] args)
    {
        var m = typeof(CallState).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(CallState), method);
        await (Task)m.Invoke(calls, args)!;
    }

    private static BunitContext Context(out CallState calls, bool joinOk = true, List<string>? posts = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new Api(joinOk, posts), disposeHandler: true) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        calls = new CallState(new AuthState(http, js), http, js);
        return ctx;
    }

    /// POST /api/calls/group/{chat} and /api/calls/{id}/join answer the room with LiveKit media (join 404s when
    /// refused); heartbeat / GET keep it live; signal answers it ended; /api/meetings/join/weekly-ict = a meeting.
    private sealed class Api(bool joinOk, List<string>? posts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) posts?.Add(path);
            object? body = null;
            if (request.Method == HttpMethod.Post && path == $"/api/calls/group/{ChatId}") body = Room();
            else if (request.Method == HttpMethod.Post && path == $"/api/calls/{CallId}/join" && joinOk) body = Room();
            else if (request.Method == HttpMethod.Post && path == "/api/calls/signal") body = Room(status: CallStatus.Ended, media: false);
            else if (request.Method == HttpMethod.Get && path == "/api/meetings/join/weekly-ict")
                body = new MeetingJoinInfo(MeetingId, "Weekly ICT", "weekly-ict", null, "wss://lk", "tok");
            else if (path == $"/api/calls/{CallId}/heartbeat" || (request.Method == HttpMethod.Get && path == $"/api/calls/{CallId}")) body = Room();
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), System.Text.Encoding.UTF8, "application/json"),
                });
        }
    }
}
