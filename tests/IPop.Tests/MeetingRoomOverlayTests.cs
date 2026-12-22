using System.Net;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// The in-room meeting view (FaceTime-style) and its minimized floating window, driven by MeetingRoomState.
[Collection("AvatarPhotos")]
public class MeetingRoomOverlayTests
{
    [Fact]
    public void Nothing_renders_when_not_in_a_room()
    {
        using var ctx = Context(out _);
        Assert.Empty(ctx.Render<MeetingRoomOverlay>().FindAll(".mr-meet, .mx-float"));
    }

    [Fact]
    public void In_a_room_shows_controls_and_recording_menu_with_both_choices()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Contains("Arabika", cut.Find(".mr-top").TextContent);
        cut.Find("button.mr-rec").Click();
        var menu = cut.Find(".mr-menu").TextContent;
        Assert.Contains("Record to this PC", menu);
        Assert.Contains("Record to server", menu);
        Assert.Contains("Everyone here will see that you're recording.", menu);
    }

    [Fact]
    public void Server_recording_shows_the_banner_with_who_started_it_and_greys_the_server_option()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomMetadata("""{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""");
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Contains("started by Budi", cut.Find(".mr-recbar").TextContent);
        cut.Find("button.mr-rec").Click();
        var stop = cut.Find(".mr-menu .mr-opt-stop").TextContent;
        Assert.Contains("Stop server recording", stop);
        Assert.Contains("Started by Budi", stop);
    }

    [Fact]
    public void Clearing_the_room_metadata_removes_the_server_recording_banner()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomMetadata("""{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""");
        var cut = ctx.Render<MeetingRoomOverlay>();
        state.OnRoomMetadata("{}");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mr-recbar")));
        Assert.Null(state.RecordingServer);
    }

    [Fact]
    public void Video_not_allowed_disables_the_camera_button()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", false, "me"));
        Assert.True(ctx.Render<MeetingRoomOverlay>().Find("button.mr-cam").HasAttribute("disabled"));
    }

    [Fact]
    public void Video_off_notice_shows_the_island_and_disables_the_camera()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.False(cut.Find("button.mr-cam").HasAttribute("disabled"));
        state.OnRoomNotice("video_off", null);
        cut.WaitForAssertion(() => Assert.Contains("Video turned off for Arabika", cut.Find(".mr-island").TextContent));
        Assert.True(cut.Find("button.mr-cam").HasAttribute("disabled"));
    }

    [Fact]
    public void People_from_the_browser_fill_the_subtitle_and_the_people_sheet()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomPeople([
            new("me", "Bagastyo", false, true, false, false, false, true),
            new("u2", "Budi Darmawan", true, true, false, true, false, false),
        ]);
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Contains("2 people", cut.Find(".mr-top").TextContent);
        Assert.True(state.MicOn);
        cut.Find("button.mr-people-btn").Click();
        var sheet = cut.Find(".mr-people").TextContent;
        Assert.Contains("2 of 20", sheet);
        Assert.Contains("Budi Darmawan", sheet);
        Assert.Contains("Sharing screen", sheet);
    }

    [Fact]
    public void Minimize_shows_the_floating_window_and_keeps_the_media_containers()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-minimize").Click();
        Assert.NotNull(cut.Find(".mx-float"));
        Assert.Empty(cut.FindAll(".mr-pill"));               // the pill is gone for good
        Assert.NotNull(cut.Find("#mr-strip"));               // still in the DOM so video keeps playing
        Assert.NotNull(cut.Find("#mr-stage"));
        Assert.Contains("mr-hidden", cut.Find(".mr-meet").ClassName);
        cut.Find(".mx-float .fx").Click();
        Assert.Empty(cut.FindAll(".mx-float"));
        Assert.DoesNotContain("mr-hidden", cut.Find(".mr-meet").ClassName);
    }

    [Fact]
    public async Task Join_is_refused_while_a_call_is_live()
    {
        using var ctx = Context(out var state, out var calls);
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, new CallRoomDto(
            Guid.NewGuid(), CallKind.User, CallStatus.Active, null, Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow, null, null,
            [new CallParticipantDto(Guid.NewGuid(), "200", "Budi Santoso", CallParticipantStatus.Accepted, false, false, null)]));
        Assert.True(calls.HasLiveCall);
        var (error, _) = await state.JoinAsync("arabika");
        Assert.Equal("in_call", error);
        Assert.Null(state.Room);
    }

    [Fact]
    public async Task Join_failing_in_the_browser_leaves_no_room_and_a_retry_really_connects()
    {
        using var ctx = Context(out var state, out _, JoinOk);
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetException(new JSException("getUserMedia blew up"));

        var (error, _) = await state.JoinAsync("arabika");

        Assert.Equal("connect_failed", error);
        Assert.Null(state.Room);
        Assert.Empty(state.People);
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.leave"]);

        await state.JoinAsync("arabika");      // not a phantom "already in this room" success
        Assert.Equal(2, ctx.JSInterop.Invocations["ipopRooms.join"].Count);
    }

    // Native Android app: a Meeting Room is a call to the phone (AudioRouter only routes sound while one is active, so the Audio
    // menu's Speaker rows said "can't be used" in a room). ipopNative is missing in a browser: that must never break a join.

    [Fact]
    public async Task Joining_a_room_tells_the_native_app_a_call_started_and_leaving_ends_it_after_the_media_is_closed()
    {
        using var ctx = Context(out var state, out _, JoinOk);
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetResult(true);
        var leave = ctx.JSInterop.SetupVoid("ipopRooms.leave");

        var (error, _) = await state.JoinAsync("arabika");

        Assert.Null(error);
        Assert.Equal("Arabika", Assert.Single(ctx.JSInterop.Invocations["ipopNative.callStarted"]).Arguments[0]);
        Assert.Empty(ctx.JSInterop.Invocations["ipopNative.callEnded"]);

        var leaving = state.LeaveAsync();
        Assert.Empty(ctx.JSInterop.Invocations["ipopNative.callEnded"]);   // the stream is still closing
        leave.SetVoidResult();
        await leaving;
        Assert.Single(ctx.JSInterop.Invocations["ipopNative.callEnded"]);
        Assert.Null(state.Room);
    }

    [Fact]
    public async Task A_join_that_fails_in_the_browser_ends_the_native_call_it_started()
    {
        using var ctx = Context(out var state, out _, JoinOk);
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetResult(false);

        var (error, _) = await state.JoinAsync("arabika");

        Assert.Equal("connect_failed", error);
        Assert.Single(ctx.JSInterop.Invocations["ipopNative.callStarted"]);
        Assert.Single(ctx.JSInterop.Invocations["ipopNative.callEnded"]);
    }

    [Fact]
    public async Task Without_the_native_app_a_join_still_works()
    {
        using var ctx = Context(out var state, out _, JoinOk);
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetResult(true);
        ctx.JSInterop.SetupVoid("ipopNative.callStarted").SetException(new JSException("ipopNative is not defined"));
        ctx.JSInterop.SetupVoid("ipopNative.callEnded").SetException(new JSException("ipopNative is not defined"));

        Assert.Null((await state.JoinAsync("arabika")).Error);
        await state.LeaveAsync();
        Assert.Null(state.Room);
    }

    [Fact]
    public async Task Leaving_a_room_does_not_end_the_native_call_of_a_live_1to1_call()
    {
        // A 1:1 / group call ends the room first (MediaStarting) and owns the phone's call state from then on.
        using var ctx = Context(out var state, out var calls);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, new CallRoomDto(
            Guid.NewGuid(), CallKind.User, CallStatus.Active, null, Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow, null, null,
            [new CallParticipantDto(Guid.NewGuid(), "200", "Budi Santoso", CallParticipantStatus.Accepted, false, false, null)]));

        await state.LeaveAsync();

        Assert.Null(state.Room);
        Assert.Empty(ctx.JSInterop.Invocations["ipopNative.callEnded"]);
    }

    [Fact]
    public async Task Switching_rooms_clears_the_old_room_even_if_the_browser_leave_throws()
    {
        using var ctx = Context(out var state, out _, new Json("""
            {"key":"kalosi","name":"Kalosi","liveKitRoom":"hall-kalosi","url":"wss://x","token":"token-b","videoAllowed":true,"identity":"me"}
            """));
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "token-a", true, "me"));
        state.OnRoomPeople([new("me", "Bagastyo", false, true, false, false, false, true)]);
        state.OnRoomMetadata("""{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""");
        ctx.JSInterop.SetupVoid("ipopRooms.leave").SetException(new InvalidOperationException("JS runtime gone"));
        ctx.JSInterop.Setup<bool>("ipopRooms.join", _ => true).SetResult(true);

        var (error, _) = await state.JoinAsync("kalosi");

        Assert.Null(error);
        Assert.Equal("kalosi", state.Room?.Key);
        Assert.Empty(state.People);
        Assert.Null(state.RecordingServer);
        Assert.False(state.MicOn);
        Assert.Equal("token-b", Assert.Single(ctx.JSInterop.Invocations["ipopRooms.join"]).Arguments[1]);
    }

    [Fact]
    public async Task Leave_clears_the_room_even_if_the_browser_leave_throws()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        ctx.JSInterop.SetupVoid("ipopRooms.leave").SetException(new TaskCanceledException());
        await state.LeaveAsync();
        Assert.Null(state.Room);
    }

    [Fact]
    public async Task Join_network_failure_returns_an_error_instead_of_throwing()
    {
        using var ctx = Context(out var state, out _, new Throwing());
        var (error, _) = await state.JoinAsync("arabika");
        Assert.Equal("media_unavailable", error);
        Assert.Null(state.Room);
        Assert.Empty(ctx.JSInterop.Invocations["ipopRooms.join"]);
    }

    [Fact]
    public async Task Share_result_applies_the_requested_state_even_if_people_updated_meanwhile()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        var share = ctx.JSInterop.Setup<string>("ipopRooms.setShare", inv => (bool)inv.Arguments[0]! == true);

        var toggle = state.ToggleShareAsync();
        // The browser publishes the share before setShare resolves; OnRoomPeople already reports it.
        state.OnRoomPeople([new("me", "Bagastyo", false, false, false, true, false, true)]);
        Assert.True(state.Sharing);
        share.SetResult("ok");
        Assert.Equal("ok", await toggle);

        Assert.True(state.Sharing);
        Assert.True((bool)ctx.JSInterop.Invocations["ipopRooms.setShare"].Single().Arguments[0]!);
    }

    [Fact]
    public async Task Stopping_a_server_recording_that_fails_shows_a_toast()
    {
        using var ctx = Context(out var state, out _, new Status(HttpStatusCode.ServiceUnavailable));
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomPeople([new("me", "Bagastyo", false, false, false, false, false, true)]);
        state.OnRoomMetadata("""{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""");
        var cut = ctx.Render<MeetingRoomOverlay>();

        cut.Find("button.mr-rec").Click();     // opens the menu
        cut.Find(".mr-menu .mr-opt-stop").Click();
        var confirm = ctx.Services.GetRequiredService<ConfirmService>();
        cut.WaitForAssertion(() => Assert.NotNull(confirm.Current));
        confirm.Resolve(true);

        cut.WaitForAssertion(() => Assert.Contains(toasts.Active, t => t.Message == "Could not stop the recording. Try again." && t.Kind == ToastKind.Error));
        Assert.NotNull(state.RecordingServer); // metadata stays the source of truth for the banner
        Assert.NotEmpty(cut.FindAll(".mr-recbar"));
    }

    [Fact]
    public async Task Stop_server_recording_reports_ok_and_network_errors()
    {
        using var ok = Context(out var okState, out _, new Status(HttpStatusCode.OK));
        Assert.Equal("not_found", await okState.StopServerRecordingAsync());   // nothing recording
        okState.OnRoomMetadata("""{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""");
        Assert.Null(await okState.StopServerRecordingAsync());

        using var down = Context(out var downState, out _, new Throwing());
        downState.OnRoomMetadata("""{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""");
        Assert.Equal("egress_unavailable", await downState.StopServerRecordingAsync());
    }

    // ---------------------------------------------------------------- final review fixes

    private const string ServerRecMeta = """{"recording":{"id":"7f1c0a4e-0000-4000-8000-000000000001","by":"Budi","startedAt":"2026-10-11T03:00:00Z"}}""";

    [Fact]
    public void Server_recording_never_turns_record_into_a_one_click_stop()
    {
        using var ctx = Context(out var state, out _, new Recorder());
        var api = ctx.Services.GetRequiredService<Recorder>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomPeople([new("me", "Bagastyo", false, true, false, false, false, true)]);
        state.OnRoomMetadata(ServerRecMeta);
        var cut = ctx.Render<MeetingRoomOverlay>();

        var rec = cut.Find("button.mr-rec");
        Assert.Contains("Record", rec.TextContent);
        Assert.DoesNotContain("Stop", rec.TextContent);
        rec.Click();

        Assert.Empty(api.Posts);                                      // nothing stopped
        var menu = cut.Find(".mr-menu");
        var pc = menu.QuerySelectorAll(".mr-opt").First(b => b.TextContent.Contains("Record to this PC"));
        Assert.False(pc.HasAttribute("disabled"));                    // Record to this PC stays available
        Assert.NotNull(menu.QuerySelector(".mr-opt-stop"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stopping_the_server_recording_asks_first_and_only_stops_when_confirmed(bool confirmed)
    {
        using var ctx = Context(out var state, out _, new Recorder());
        var api = ctx.Services.GetRequiredService<Recorder>();
        var confirm = ctx.Services.GetRequiredService<ConfirmService>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomMetadata(ServerRecMeta);
        var cut = ctx.Render<MeetingRoomOverlay>();

        cut.Find("button.mr-rec").Click();
        cut.Find(".mr-menu .mr-opt-stop").Click();
        cut.WaitForAssertion(() => Assert.Equal("Stop the server recording for everyone?", confirm.Current?.Title));
        Assert.Empty(api.Posts);
        confirm.Resolve(confirmed);

        if (confirmed)
            cut.WaitForAssertion(() => Assert.Equal(["/api/meeting-rooms/recordings/7f1c0a4e-0000-4000-8000-000000000001/stop"], api.Posts));
        else { Thread.Sleep(100); Assert.Empty(api.Posts); }
    }

    [Fact]
    public void Own_pc_recording_is_still_a_one_click_stop()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomPeople([new("me", "Bagastyo", false, true, false, false, true, true)]);
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Contains("Stop", cut.Find("button.mr-rec").TextContent);
        cut.Find("button.mr-rec").Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.stopPcRecording"]);
        Assert.Empty(cut.FindAll(".mr-menu"));
    }

    [Fact]
    public void Record_to_server_shows_the_real_retention_days()
    {
        using var ctx = Context(out var state);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me", RetentionDays: 30));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-rec").Click();
        Assert.Contains("Saved for 30 days.", cut.Find(".mr-menu").TextContent);
        Assert.DoesNotContain("90 days", cut.Find(".mr-menu").TextContent);
    }

    [Fact]
    public void Full_server_is_marked_in_the_menu_before_it_is_clicked()
    {
        using var ctx = Context(out var state, out _, new Recorders(full: true));
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-rec").Click();
        cut.WaitForAssertion(() => Assert.True(cut.Find(".mr-opt-srv").HasAttribute("disabled")));
        Assert.Contains("Full right now: other meetings are using every server recorder.", cut.Find(".mr-opt-srv").TextContent);
        Assert.False(cut.FindAll(".mr-opt")[0].HasAttribute("disabled"));   // Record to this PC stays open
    }

    [Fact]
    public async Task A_record_menu_left_open_on_full_opens_up_when_a_recorder_is_free_again()
    {
        var api = new Recorders(full: true);
        using var ctx = Context(out var state, out _, api);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        async Task TenSeconds() { for (var i = 0; i < 10; i++) await cut.InvokeAsync(cut.Instance.TickAsync); }

        cut.Find("button.mr-rec").Click();
        cut.WaitForAssertion(() => Assert.True(cut.Find(".mr-opt-srv").HasAttribute("disabled")));
        await TenSeconds();
        Assert.True(cut.Find(".mr-opt-srv").HasAttribute("disabled"));   // still full

        api.Full = false;
        await TenSeconds();
        Assert.False(cut.Find(".mr-opt-srv").HasAttribute("disabled"));
        Assert.DoesNotContain("Full right now", cut.Find(".mr-opt-srv").TextContent);

        var asked = api.Asked;
        await TenSeconds();
        Assert.Equal(asked, api.Asked);   // free: nothing left to wait for
        api.Full = true;
        cut.Find("button.mr-rec").Click();   // close
        cut.Find("button.mr-rec").Click();   // open: full again
        cut.WaitForAssertion(() => Assert.True(cut.Find(".mr-opt-srv").HasAttribute("disabled")));
        cut.Find("button.mr-rec").Click();
        asked = api.Asked;
        await TenSeconds();
        Assert.Equal(asked, api.Asked);   // closed while full: no polling
    }

    [Fact]
    public void Losing_the_last_recorder_after_the_click_says_the_meeting_goes_on_and_offers_this_pc()
    {
        using var ctx = Context(out var state, out _, new Recorders(full: false));
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-rec").Click();
        cut.Find(".mr-opt-srv").Click();
        cut.WaitForAssertion(() => Assert.Equal("Server recording is full", cut.Find("#mr-full-t").TextContent));
        Assert.Contains("Your meeting continues.", cut.Find("#mr-full-d").TextContent);
        cut.Find(".mr-full .mr-def").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mr-full")));
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.startPcRecording"]);
        Assert.NotNull(state.Room);
    }

    private sealed class Recorders(bool full) : HttpMessageHandler
    {
        public bool Full { get; set; } = full;
        public int Asked { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/meeting-rooms/recorders") Asked++;
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/api/meeting-rooms/recorders" => Reply(HttpStatusCode.OK, Full ? """{"full":true}""" : """{"full":false}"""),
                "/api/meeting-rooms/arabika/recordings" => Reply(HttpStatusCode.Conflict, """{"code":"recorders_full"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        }
        private static HttpResponseMessage Reply(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("place")]
    public async Task Taking_a_call_leaves_the_meeting_room_first_with_a_toast(string how)
    {
        using var ctx = Context(out var state, out var calls);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        if (how == "accept")
        {
            typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, new CallRoomDto(
                Guid.NewGuid(), CallKind.User, CallStatus.Ringing, null, Guid.NewGuid(), DateTime.UtcNow, null, null, null,
                [new CallParticipantDto(Guid.NewGuid(), "200", "Budi Santoso", CallParticipantStatus.Accepted, false, false, null)]));
            await calls.AcceptCurrentAsync();
        }
        else await calls.CreateAsync("200");

        Assert.Null(state.Room);
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.leave"]);
        Assert.Contains(toasts.Active, t => t.Message == "You left Arabika to take the call.");
    }

    [Fact]
    public async Task Joining_a_group_call_leaves_the_meeting_room_first()
    {
        using var ctx = Context(out var state, out var calls);
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        await calls.StartGroupAsync(Guid.NewGuid());
        Assert.Null(state.Room);
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.leave"]);
    }

    [Fact]
    public async Task Taking_a_call_without_a_room_does_nothing_to_rooms()
    {
        using var ctx = Context(out _, out var calls);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        await calls.CreateAsync("200");
        Assert.Empty(ctx.JSInterop.Invocations["ipopRooms.leave"]);
        Assert.DoesNotContain(toasts.Active, t => t.Message.Contains("to take the call"));
    }

    [Fact]
    public void Unexpected_disconnect_says_so()
    {
        using var ctx = Context(out var state);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        state.OnRoomState("disconnected");          // network/server dropped us
        Assert.Null(state.Room);
        Assert.Contains(toasts.Active, t => t.Message == "You were disconnected from Arabika.");
    }

    [Fact]
    public async Task Pressing_leave_shows_no_disconnect_toast()
    {
        using var ctx = Context(out var state);
        var toasts = ctx.Services.GetRequiredService<ToastService>();
        state.SetForTest(new("arabika", "Arabika", "hall-arabika", "wss://x", "t", true, "me"));
        // The browser reports "disconnected" from inside ipopRooms.leave, before it resolves.
        var js = ctx.JSInterop.SetupVoid("ipopRooms.leave");
        var leave = state.LeaveAsync();
        state.OnRoomState("disconnected");
        js.SetVoidResult();
        await leave;
        Assert.Null(state.Room);
        Assert.DoesNotContain(toasts.Active, t => t.Message.Contains("disconnected"));
    }

    /// Records every POST path; answers 200 with an empty object.
    private sealed class Recorder : HttpMessageHandler
    {
        public List<string> Posts { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post) lock (Posts) Posts.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private static readonly HttpMessageHandler JoinOk = new Json("""
        {"key":"arabika","name":"Arabika","liveKitRoom":"hall-arabika","url":"wss://x","token":"t","videoAllowed":true,"identity":"me"}
        """);

    [Fact]
    public void Confirm_dialogs_and_toasts_open_above_the_room()
    {
        // "Stop server recording" asks through ConfirmHost. The room is a full-screen layer (z-index 1100) above the
        // app's confirm (91) and toasts (120), so without a lift the dialog opened underneath it: nobody could
        // click Stop recording, and its error toast was hidden too (found in the NAS end-to-end run).
        var css = File.ReadAllText(Path.Combine(RepoRoot(), "src/IPop.Web/wwwroot/css/modules/meeting-rooms.css"));
        int Z(string selector)
        {
            var m = System.Text.RegularExpressions.Regex.Match(css, "(?m)^" + System.Text.RegularExpressions.Regex.Escape(selector) + @"\s*\{[^}]*z-index:\s*(\d+)");
            Assert.True(m.Success, $"no z-index for {selector}");
            return int.Parse(m.Groups[1].Value);
        }
        var room = Z(".mr-meet");
        Assert.True(Z("body:has(.mr-meet:not(.mr-hidden)) .confirm-backdrop") > room);
        Assert.True(Z("body:has(.mr-meet:not(.mr-hidden)) .confirm-center") > room);
        Assert.True(Z("body:has(.mr-meet:not(.mr-hidden)) .toast-host") > room);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(source) ?? "" })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
            if (dir is not null) return dir.FullName;
        }
        throw new DirectoryNotFoundException("IPop.slnx not found");
    }

    internal static BunitContext Context(out MeetingRoomState state) => Context(out state, out _);

    private static BunitContext Context(out MeetingRoomState state, out CallState calls, HttpMessageHandler? handler = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(handler ?? new NotFound(), disposeHandler: false) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        calls = new CallState(auth, http, js);
        var toasts = new ToastService();
        state = new MeetingRoomState(auth, js, calls, toasts);
        ctx.Services.AddSingleton(new PhoneState(js));
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(http);
        if (handler is Recorder r) ctx.Services.AddSingleton(r);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Status(HttpStatusCode code) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code));
    }

    private sealed class Throwing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("network down");
    }

    /// POST …/join answers with the given body; every other request 404s.
    private sealed class Json(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/join")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
