using Bunit;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Xunit;
using P = IPop.Web.Services.MeetingRoomState.Person;

namespace IPop.Tests;

/// The minimized meeting window (mockup meeting-better 04-07) that replaced the .mr-pill.
[Collection("AvatarPhotos")]
public class MeetingFloatWindowTests
{
    private static P Me(bool speaking = false, bool cam = false, bool share = false) => new("me", "Bagastyo Putra", speaking, true, cam, share, false, true);
    private static P Rina(bool speaking = false, bool cam = false, bool share = false) => new("rina", "Rina Wulandari", speaking, true, cam, share, false, false);
    private static P Budi(bool speaking = false, bool cam = false) => new("budi", "Budi Santoso", speaking, true, cam, false, false, false);

    [Fact]
    public void Pick_prefers_someone_elses_screen_then_the_speaker_then_the_last_speaker()
    {
        var share = MeetingFloat.Pick([Me(), Rina(share: true), Budi(speaking: true, cam: true)], null)!;
        Assert.Equal(("rina", true, "screen"), (share.Person.Identity, share.Screen, share.Source));

        var speaker = MeetingFloat.Pick([Me(), Rina(cam: true), Budi(speaking: true, cam: true)], "rina")!;
        Assert.Equal(("budi", "camera"), (speaker.Person.Identity, speaker.Source));

        var quiet = MeetingFloat.Pick([Me(), Rina(), Budi(cam: true)], "rina")!;
        Assert.Equal("rina", quiet.Person.Identity);      // nobody talks: keep the last speaker
        Assert.Null(quiet.Source);                          // no camera: initials
    }

    [Fact]
    public void Pick_keeps_the_current_speaker_while_two_talk_and_ignores_your_own_voice_and_screen()
    {
        Assert.Equal("budi", MeetingFloat.Pick([Me(speaking: true), Rina(speaking: true), Budi(speaking: true)], "budi")!.Person.Identity);
        Assert.Equal("rina", MeetingFloat.Pick([Me(speaking: true, share: true), Rina(), Budi(cam: false)], null)!.Person.Identity);
        Assert.Equal("budi", MeetingFloat.Pick([Me(), Rina(), Budi(cam: true)], null)!.Person.Identity);   // someone on camera
        var alone = MeetingFloat.Pick([Me(cam: true)], null)!;
        Assert.True(alone.Person.IsLocal);
        Assert.Equal("camera", alone.Source);
        Assert.Null(MeetingFloat.Pick([], null));
    }

    [Fact]
    public void Names_are_short_and_initials_two_letters()
    {
        Assert.Equal("Rina W.", MeetingFloat.ShortName(Rina()));
        Assert.Equal("You", MeetingFloat.ShortName(Me()));
        Assert.Equal("Budi", MeetingFloat.ShortName(new("b", "Budi", false, false, false, false, false, false)));
        Assert.Equal("RW", MeetingFloat.Initials(Rina()));
    }

    [Fact]
    public void Minimized_window_shows_speaker_room_and_labelled_controls()
    {
        using var ctx = MeetingRoomOverlayTests.Context(out var state);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, "me"));
        state.OnRoomPeople([Me(), Rina(speaking: true), Budi()]);
        state.Minimized = true;
        var cut = ctx.Render<MeetingRoomOverlay>();

        var win = cut.Find(".mx-float");
        Assert.Contains("mr-r-kalosi", win.ClassName);          // room colour
        Assert.Equal("Meeting Kalosi, minimized", win.GetAttribute("aria-label"));
        Assert.Null(win.GetAttribute("style"));                  // position belongs to meeting-float.js
        Assert.Contains("Rina W.", cut.Find(".mx-float .who").TextContent);
        Assert.Contains("talk", cut.Find(".mx-float .who").ClassName);
        Assert.Equal("RW", cut.Find(".mx-float .fav .ring").TextContent);   // no camera: initials
        Assert.Contains("3 in room", cut.Find(".mx-float .fmeta").TextContent);
        Assert.Equal("Back to meeting", cut.Find(".mx-float .fx").GetAttribute("aria-label"));
        Assert.Equal("Move meeting window", cut.Find(".mx-float .grip").GetAttribute("aria-label"));
        Assert.Equal("Leave meeting", cut.Find(".mx-float .fb.leave").GetAttribute("aria-label"));
        Assert.Equal(2, cut.FindAll(".mx-float video.mxf-v").Count);

        Assert.False((bool)Assert.Single(ctx.JSInterop.Invocations["ipopMeetingFloat.attach"]).Arguments[1]!);   // not minimized by the user: no focus move
        var show = ctx.JSInterop.Invocations["ipopMeetingFloat.show"].Last();
        Assert.Equal("rina", show.Arguments[0]);
        Assert.Null(show.Arguments[1]);
    }

    [Fact]
    public void Muted_mic_is_red_camera_off_is_not_and_recording_shows_rec()
    {
        using var ctx = MeetingRoomOverlayTests.Context(out var state);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, "me"));
        state.OnRoomPeople([new("me", "Bagastyo", false, false, false, false, true, true), Rina(cam: true)]);
        state.Minimized = true;
        var cut = ctx.Render<MeetingRoomOverlay>();

        var mic = cut.Find(".mx-float .mxf-mic");
        Assert.Contains("off", mic.ClassName);
        Assert.Equal("Unmute", mic.GetAttribute("aria-label"));
        Assert.Null(mic.GetAttribute("aria-pressed"));            // the label carries the state
        var cam = cut.Find(".mx-float .mxf-cam");
        Assert.DoesNotContain("off", cam.ClassName);
        Assert.Equal("Start video", cam.GetAttribute("aria-label"));
        Assert.Null(cam.GetAttribute("aria-pressed"));
        Assert.NotNull(cut.Find(".mx-float .rec"));
        Assert.Contains("has-v", cut.Find(".mx-float .fv").ClassName);
        Assert.Empty(cut.FindAll(".mx-float .fav"));
        Assert.Equal("camera", ctx.JSInterop.Invocations["ipopMeetingFloat.show"].Last().Arguments[1]);
    }

    [Fact]
    public void Mute_camera_and_leave_use_the_dock_actions()
    {
        using var ctx = MeetingRoomOverlayTests.Context(out var state);
        ctx.JSInterop.Setup<bool>("ipopRooms.setMic", _ => true).SetResult(true);
        ctx.JSInterop.Setup<bool>("ipopRooms.setCamera", _ => true).SetResult(true);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, "me"));
        state.OnRoomPeople([new("me", "Bagastyo", false, false, false, false, false, true), Rina()]);
        state.Minimized = true;
        var cut = ctx.Render<MeetingRoomOverlay>();

        cut.Find(".mx-float .mxf-mic").Click();
        Assert.True((bool)ctx.JSInterop.Invocations["ipopRooms.setMic"].Single().Arguments[0]!);
        cut.WaitForAssertion(() => Assert.Equal("Mute", cut.Find(".mx-float .mxf-mic").GetAttribute("aria-label")));
        cut.Find(".mx-float .mxf-cam").Click();
        Assert.True((bool)ctx.JSInterop.Invocations["ipopRooms.setCamera"].Single().Arguments[0]!);
        Assert.True(state.Minimized);                             // controls never open the meeting

        cut.Find(".mx-float .fb.leave").Click();
        cut.WaitForAssertion(() => Assert.Null(state.Room));
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.leave"]);
        Assert.Empty(cut.FindAll(".mx-float"));
        Assert.NotEmpty(ctx.JSInterop.Invocations["ipopMeetingFloat.detach"]);
    }

    [Fact]
    public void Tapping_the_video_returns_to_the_meeting_and_unread_shows_on_the_expand_button()
    {
        using var ctx = MeetingRoomOverlayTests.Context(out var state);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", false, "me"));
        state.OnRoomPeople([Me(), Rina()]);
        state.Minimized = true;
        typeof(MeetingRoomState).GetProperty(nameof(MeetingRoomState.Unread))!.SetValue(state, 3);
        var cut = ctx.Render<MeetingRoomOverlay>();

        Assert.Equal("3", cut.Find(".mx-float .fx .mxf-badge").TextContent);
        Assert.True(cut.Find(".mx-float .mxf-cam").HasAttribute("disabled"));     // admin turned video off
        cut.Find(".mx-float .fav").Click();
        Assert.False(state.Minimized);
        Assert.Empty(cut.FindAll(".mx-float"));
        Assert.DoesNotContain("mr-hidden", cut.Find(".mr-meet").ClassName);
    }

    [Fact]
    public void Focus_moves_to_back_to_meeting_only_when_the_user_minimized()
    {
        using var ctx = MeetingRoomOverlayTests.Context(out var state);
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("button.mr-minimize").Click();
        Assert.True((bool)Assert.Single(ctx.JSInterop.Invocations["ipopMeetingFloat.attach"]).Arguments[1]!);
    }

    [Fact]
    public void A_browser_script_error_does_not_break_the_window()
    {
        using var ctx = MeetingRoomOverlayTests.Context(out var state);
        ctx.JSInterop.SetupVoid("ipopMeetingFloat.attach", _ => true).SetException(new Microsoft.JSInterop.JSException("ipopMeetingFloat is not defined"));
        state.SetForTest(new("kalosi", "Kalosi", "hall-kalosi", "wss://x", "t", true, "me"));
        state.OnRoomPeople([Me(), Rina()]);
        state.Minimized = true;
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.Contains("Rina W.", cut.Find(".mx-float .who").TextContent);
        cut.Find(".mx-float .fx").Click();
        Assert.False(state.Minimized);
    }
}
