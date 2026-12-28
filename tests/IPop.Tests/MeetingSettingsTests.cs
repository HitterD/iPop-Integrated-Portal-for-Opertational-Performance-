using System.Net;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Components.Phone;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// Meeting settings in a Meeting Room (tahap 1 of the "meeting lebih baik" mockup, pairs 01, 02, 03, 08, 09): the header gear, the
/// Devices | Sound panel (the Audio panel, extended), Camera + Flip, the sound switches and quality, and the "You're muted" prompt.
/// The audio itself is js/meeting-audio.js (tests/meeting-audio.test.cjs); this is only what is drawn and what is asked of the page.
[Collection("AvatarPhotos")]
public class MeetingSettingsTests
{
    private static SoundSettings Sound(bool ns = true, bool ec = true, bool agc = true, bool hint = true, string quality = "high", bool auto = true, bool metered = false) =>
        new(ns, ec, agc, hint, quality, auto, metered, quality == "high" ? 48000 : 24000);

    private static readonly AudioPanel Devices = new(
        [new AudioDevice("", "Default - Speakers A"), new AudioDevice("usb", "Jabra Evolve2 65")],
        [new AudioDevice("", "Default - Speakers A"), new AudioDevice("usb-out", "Jabra Evolve2 65")], "", "");

    private static CameraChoice[] FrontBack(string on = "front") =>
        [new("front", "Front camera lens", "user", on == "front"), new("back", "Back camera lens", "environment", on == "back")];

    private static (BunitContext Ctx, MeetingRoomState Rooms) Context(bool phone, SoundSettings? sound = null, CameraChoice[]? cameras = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<AudioPanel>("ipopCallDevices.describe").SetResult(Devices);
        ctx.JSInterop.Setup<SoundSettings>("ipopMeetingAudio.get").SetResult(sound ?? Sound());
        ctx.JSInterop.Setup<List<CameraChoice>>("ipopRooms.listCameraDevices").SetResult((cameras ?? []).ToList());
        var http = new HttpClient(new NotFound()) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        var calls = new CallState(auth, http, js);
        var phoneState = new PhoneState(js);
        phoneState.OnPhoneChanged(phone);
        var toasts = new ToastService();
        var rooms = new MeetingRoomState(auth, js, calls, toasts);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(phoneState);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(rooms);
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        rooms.SetForTest(new("kalosi", "Kalosi", "qa-settings-kalosi", "ws://localhost:1", "t", true, "me"));
        return (ctx, rooms);
    }

    private static void Me(MeetingRoomState rooms, bool mic, bool cam) =>
        rooms.OnRoomPeople([new MeetingRoomState.Person("me", "Me", false, mic, cam, false, false, true)]);

    // ── gear + panel ─────────────────────────────────────────────────────────────

    [Fact]
    public void Desktop_header_has_a_gear_that_opens_Meeting_settings_below_it_and_the_dock_Audio_opens_the_same_panel_above_the_dock()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        var gear = cut.Find("#mr-settings-btn");
        Assert.Equal("Meeting settings", gear.GetAttribute("aria-label"));
        Assert.Equal("false", gear.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".callx-audio-pop"));

        gear.Click();
        var pop = cut.Find(".callx-audio-pop");
        Assert.Equal("Meeting settings", pop.GetAttribute("aria-label"));
        Assert.Contains("from-top", pop.ClassName);
        Assert.Equal(["Devices", "Sound"], cut.FindAll(".mx-tabs [role=tab]").Select(t => t.TextContent.Trim()));
        Assert.Equal("true", cut.Find(".mx-tabs .on").GetAttribute("aria-selected"));
        Assert.Equal("true", cut.Find("#mr-settings-btn").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll("[role=radiogroup][aria-label=Speaker]"));
        Assert.NotEmpty(cut.FindAll("[role=radiogroup][aria-label=Microphone]"));

        cut.Find(".callx-audio-scrim").Click();
        Assert.Empty(cut.FindAll(".callx-audio-pop"));

        cut.Find(".mr-audio").Click();
        var dock = cut.Find(".callx-audio-pop");
        Assert.DoesNotContain("from-top", dock.ClassName);
        Assert.Equal("Meeting settings", dock.GetAttribute("aria-label"));
        Assert.NotEmpty(cut.FindAll(".mx-tabs"));
    }

    [Fact]
    public void The_panel_remembers_the_tab_it_was_left_on()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("#mr-settings-btn").Click();
        cut.FindAll(".mx-tabs [role=tab]")[1].Click();
        Assert.Equal("Sound", cut.Find(".mx-tabs .on").TextContent.Trim());
        cut.Find(".callx-audio-scrim").Click();
        cut.Find(".mr-audio").Click();
        Assert.Equal("Sound", cut.Find(".mx-tabs .on").TextContent.Trim());
        Assert.Empty(cut.FindAll("[aria-label=Speaker]"));
    }

    [Fact]
    public void Phone_header_gear_opens_the_Meeting_settings_sheet_with_a_Devices_Sound_switch_and_the_Audio_button_opens_the_same_sheet()
    {
        var (ctx, _) = Context(true);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        var gear = cut.Find(".m-meet-top .mx-gear");
        Assert.Equal("Meeting settings", gear.GetAttribute("aria-label"));
        gear.Click();
        var sheet = cut.Find(".callx-audio-sheet");
        Assert.Contains("mx-sheet", sheet.ClassName);
        Assert.Equal("Meeting settings", sheet.GetAttribute("aria-label"));
        Assert.Equal(["Devices", "Sound"], cut.FindAll(".ph-seg [role=tab]").Select(t => t.TextContent.Trim()));
        Assert.Equal(["true", "false"], cut.FindAll(".ph-seg [role=tab]").Select(t => t.GetAttribute("aria-selected")));   // Devices is the open tab
        Assert.Empty(cut.FindAll(".mr-dock .callx-audio-sheet"));
        cut.Find(".callx-audio-sheet .ph-txtb").Click();
        Assert.Empty(cut.FindAll(".callx-audio-sheet"));

        cut.Find(".mr-audio").Click();
        Assert.Equal("Meeting settings", cut.Find(".callx-audio-sheet").GetAttribute("aria-label"));
    }

    [Fact]
    public void The_Audio_panel_of_a_1to1_call_has_no_tabs_and_no_camera()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<CallAudioPanel>(p => p.Add(x => x.Open, true));
        Assert.Equal("Audio", cut.Find(".callx-audio-pop").GetAttribute("aria-label"));
        Assert.Empty(cut.FindAll(".mx-tabs"));
        Assert.Empty(cut.FindAll(".mx-cam"));
    }

    // ── Sound tab ────────────────────────────────────────────────────────────────

    [Fact]
    public void Sound_tab_has_the_three_voice_switches_on_Standard_and_High_and_the_muted_check_on_by_default()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("#mr-settings-btn").Click();
        cut.FindAll(".mx-tabs [role=tab]")[1].Click();
        var rows = cut.FindAll(".mx-row");
        Assert.Equal(["Noise suppression", "Echo cancellation", "Auto volume", "Tell me if I talk while muted"], rows.Select(r => r.QuerySelector("b")!.TextContent));
        Assert.All(cut.FindAll("[role=switch]"), s => Assert.Equal("true", s.GetAttribute("aria-checked")));
        Assert.Equal(["Standard", "High"], cut.FindAll("[aria-label='Audio quality'] [role=radio]").Select(r => r.QuerySelector("b")!.TextContent));
        Assert.Equal("false", cut.FindAll("[aria-label='Audio quality'] [role=radio]")[0].GetAttribute("aria-checked"));
        Assert.Equal("true", cut.FindAll("[aria-label='Audio quality'] [role=radio]")[1].GetAttribute("aria-checked"));
        Assert.Contains("24 kbps", cut.Markup);
        Assert.Contains("48 kbps", cut.Markup);
        Assert.Empty(cut.FindAll("[role=note]"));
    }

    [Fact]
    public void Turning_a_switch_off_asks_the_page_to_apply_it_and_shows_what_the_page_answers()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        ctx.JSInterop.Setup<SoundSettings>("ipopRooms.setSound", _ => true).SetResult(Sound(ns: false));
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("#mr-settings-btn").Click();
        cut.FindAll(".mx-tabs [role=tab]")[1].Click();
        cut.Find("[data-k=ns] [role=switch]").Click();
        var patch = Assert.IsType<Dictionary<string, object>>(Assert.Single(ctx.JSInterop.Invocations["ipopRooms.setSound"]).Arguments[0]);
        Assert.Equal(false, patch["ns"]);
        Assert.Equal("false", cut.Find("[data-k=ns] [role=switch]").GetAttribute("aria-checked"));
        Assert.Equal("true", cut.Find("[data-k=ec] [role=switch]").GetAttribute("aria-checked"));
        Assert.Equal("true", cut.Find("[data-k=agc] [role=switch]").GetAttribute("aria-checked"));
    }

    [Fact]
    public void Picking_Standard_sends_the_quality_and_Reset_to_defaults_asks_for_a_reset()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        ctx.JSInterop.Setup<SoundSettings>("ipopRooms.setSound", _ => true).SetResult(Sound(quality: "standard", auto: false));
        ctx.JSInterop.Setup<SoundSettings>("ipopRooms.resetSound").SetResult(Sound());
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("#mr-settings-btn").Click();
        cut.FindAll(".mx-tabs [role=tab]")[1].Click();
        cut.FindAll("[aria-label='Audio quality'] [role=radio]")[0].Click();
        var patch = Assert.IsType<Dictionary<string, object>>(Assert.Single(ctx.JSInterop.Invocations["ipopRooms.setSound"]).Arguments[0]);
        Assert.Equal("standard", patch["quality"]);
        Assert.Equal("true", cut.FindAll("[aria-label='Audio quality'] [role=radio]")[0].GetAttribute("aria-checked"));
        cut.Find(".mx-reset").Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.resetSound"]);
        Assert.Equal("true", cut.FindAll("[aria-label='Audio quality'] [role=radio]")[1].GetAttribute("aria-checked"));
    }

    [Fact]
    public void On_mobile_data_Standard_is_on_by_itself_and_the_panel_says_why()
    {
        var (ctx, _) = Context(true, Sound(quality: "standard", auto: true, metered: true));
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find(".m-meet-top .mx-gear").Click();
        cut.FindAll(".ph-seg [role=tab]")[1].Click();
        Assert.Equal("true", cut.FindAll(".mx-qualp [role=radio]")[0].GetAttribute("aria-checked"));
        Assert.Contains("Standard is on to save mobile data", cut.Find("[role=note]").TextContent);
    }

    [Fact]
    public void Phone_Sound_tab_uses_the_kit_rows_and_switches()
    {
        var (ctx, _) = Context(true);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find(".m-meet-top .mx-gear").Click();
        cut.FindAll(".ph-seg [role=tab]")[1].Click();
        Assert.Equal(4, cut.FindAll(".mx-sheet .ph-row .ph-sw[role=switch]").Count);
        Assert.Equal(2, cut.FindAll(".mx-qualp [role=radio]").Count);
        Assert.Contains("Checked on this phone only. Nothing is sent while you are muted.", cut.Markup);
    }

    // ── Camera ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Phone_Devices_tab_lists_Front_and_Back_camera_with_a_Flip_button_on_the_preview_and_picks_by_id()
    {
        var (ctx, rooms) = Context(true, cameras: FrontBack());
        using var _c = ctx;
        ctx.JSInterop.Setup<int>("ipopRooms.listCameras").SetResult(2);
        ctx.JSInterop.Setup<bool>("ipopRooms.setCameraDevice", _ => true).SetResult(true);
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.InvokeAsync(() => rooms.RefreshCamerasAsync()).Wait();
        Me(rooms, mic: false, cam: true);
        cut.Find(".m-meet-top .mx-gear").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mx-cam")));
        Assert.Equal(["Front camera", "Back camera"], cut.FindAll("[aria-label=Camera] .ph-row-title").Select(t => t.TextContent));
        Assert.Equal("true", cut.FindAll("[aria-label=Camera] [role=radio]")[0].GetAttribute("aria-checked"));
        Assert.NotEmpty(cut.FindAll("video#mx-prev-video"));
        Assert.Contains("Flip", cut.Find(".mx-flipbtn").TextContent);

        cut.FindAll("[aria-label=Camera] [role=radio]")[1].Click();
        Assert.Equal("back", Assert.Single(ctx.JSInterop.Invocations["ipopRooms.setCameraDevice"]).Arguments[0]);

        cut.Find(".mx-flipbtn").Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.flipCamera"]);
    }

    [Fact]
    public void With_the_camera_off_the_preview_says_so_and_the_choice_is_used_when_it_turns_on()
    {
        var (ctx, _) = Context(false, cameras: FrontBack());
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("#mr-settings-btn").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mx-cam")));
        Assert.Contains("Camera is off", cut.Find(".mx-prev").TextContent);
        Assert.Empty(cut.FindAll(".mx-prev video"));
        Assert.Empty(cut.FindAll(".mx-flipbtn"));
        Assert.Contains("used when you turn the camera on", cut.Find(".mx-cam .cap-foot").TextContent);
        Assert.Equal(2, cut.FindAll("[aria-label=Camera] [role=radio]").Count);
    }

    [Fact]
    public void Two_cameras_of_the_same_side_show_their_own_names_and_a_room_without_video_or_cameras_has_no_Camera_section()
    {
        var (ctx, _) = Context(false, cameras: [new("a", "Integrated Webcam", "", true), new("b", "Logitech C920 HD", "", false)]);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.Find("#mr-settings-btn").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mx-cam")));
        Assert.Equal(["Integrated Webcam", "Logitech C920 HD"], cut.FindAll("[aria-label=Camera] [role=radio] span").Select(s => s.TextContent));

        var (ctx2, _) = Context(false);
        using var _c2 = ctx2;
        var none = ctx2.Render<MeetingRoomOverlay>();
        none.Find("#mr-settings-btn").Click();
        Assert.Empty(none.FindAll(".mx-cam"));
        Assert.NotEmpty(none.FindAll("[aria-label=Speaker]"));
    }

    // ── "You're muted" ───────────────────────────────────────────────────────────

    [Fact]
    public void The_muted_prompt_has_an_always_present_live_region_and_shows_Unmute_and_Dismiss_only_while_muted_and_talking()
    {
        var (ctx, rooms) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        var live = cut.Find(".mx-muted-live");
        Assert.Equal("status", live.GetAttribute("role"));
        Assert.Equal("polite", live.GetAttribute("aria-live"));
        Assert.Empty(cut.FindAll(".mx-muted"));

        cut.InvokeAsync(() => rooms.OnMutedSpeech(true));
        var prompt = cut.Find(".mx-muted");
        Assert.Contains("You're muted", prompt.TextContent);
        Assert.Contains("Others cannot hear you", prompt.TextContent);
        Assert.Contains("mx-nudge", cut.Find(".mr-mic").ClassName);
        Assert.Equal("Unmute", cut.Find(".mx-muted .mx-un").TextContent.Trim());
        Assert.Equal("Dismiss", cut.Find(".mx-muted .x").GetAttribute("aria-label"));
    }

    [Fact]
    public void Unmute_on_the_prompt_turns_the_mic_on_and_the_prompt_goes_away()
    {
        var (ctx, rooms) = Context(false);
        using var _c = ctx;
        ctx.JSInterop.Setup<bool>("ipopRooms.setMic", _ => true).SetResult(true);
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.InvokeAsync(() => rooms.OnMutedSpeech(true));
        cut.Find(".mx-muted .mx-un").Click();
        Assert.Equal(true, Assert.Single(ctx.JSInterop.Invocations["ipopRooms.setMic"]).Arguments[0]);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mx-muted")));
        Assert.False(rooms.MutedPrompt);
    }

    [Fact]
    public void Dismiss_closes_the_prompt_and_tells_the_page_to_stay_quiet_for_a_minute()
    {
        var (ctx, rooms) = Context(true);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.InvokeAsync(() => rooms.OnMutedSpeech(true));
        Assert.Equal("Looks like you are talking.", cut.Find(".mx-muted small").TextContent);   // phone: the short line
        cut.Find(".mx-muted .x").Click();
        Assert.Empty(cut.FindAll(".mx-muted"));
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.dismissMuted"]);
    }

    [Fact]
    public void An_open_mic_never_shows_the_prompt_even_if_the_page_still_says_talking()
    {
        var (ctx, rooms) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.InvokeAsync(() => rooms.OnMutedSpeech(true));
        Assert.NotEmpty(cut.FindAll(".mx-muted"));
        cut.InvokeAsync(() => Me(rooms, mic: true, cam: false));
        Assert.Empty(cut.FindAll(".mx-muted"));
        Assert.False(rooms.MutedPrompt);
    }

    [Fact]
    public void A_failed_flip_from_the_self_view_shows_the_overlay_toast()
    {
        var (ctx, rooms) = Context(true);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        cut.InvokeAsync(() => rooms.OnRoomNotice("flip_failed", null));
        Assert.Contains("Could not switch the camera.", cut.Find(".mr-toast").TextContent);
    }

    // ── the muted check follows what can be seen ─────────────────────────────────

    [Fact]
    public void The_muted_check_is_paused_while_the_meeting_is_minimized_and_released_on_restore()
    {
        var (ctx, rooms) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingRoomOverlay>();
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipopMeetingAudio.setHold");   // visible: nothing to do
        rooms.Minimized = true;
        cut.InvokeAsync(() => rooms.OnRoomPeople([]));                  // any room update re-renders the overlay
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations["ipopMeetingAudio.setHold"], i => (bool)i.Arguments[0]!));
        rooms.Minimized = false;
        cut.InvokeAsync(() => rooms.OnRoomPeople([]));
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations["ipopMeetingAudio.setHold"], i => !(bool)i.Arguments[0]!));
    }

    [Fact]
    public void Leaving_while_minimized_releases_the_hold()
    {
        var (ctx, _) = Context(false);
        using var _c = ctx;
        var cut = ctx.Render<MeetingWatchHold>(p => p.Add(x => x.Minimized, true));
        Assert.Equal(true, Assert.Single(ctx.JSInterop.Invocations["ipopMeetingAudio.setHold"]).Arguments[0]);
        ctx.DisposeComponentsAsync().GetAwaiter().GetResult();
        Assert.True(SpinWait.SpinUntil(() => ctx.JSInterop.Invocations["ipopMeetingAudio.setHold"].Count == 2, 3000));
        Assert.Equal([true, false], ctx.JSInterop.Invocations["ipopMeetingAudio.setHold"].Select(i => (bool)i.Arguments[0]!));
    }

    [Fact]
    public void The_muted_check_switch_says_the_browser_microphone_indicator_stays_on()
    {
        foreach (var phone in new[] { false, true })
        {
            var (ctx, _) = Context(phone);
            using var _c = ctx;
            var cut = ctx.Render<MeetingRoomOverlay>();
            if (phone) { cut.Find(".m-meet-top .mx-gear").Click(); cut.FindAll(".ph-seg [role=tab]")[1].Click(); }
            else { cut.Find("#mr-settings-btn").Click(); cut.FindAll(".mx-tabs [role=tab]")[1].Click(); }
            Assert.Contains("Nothing is sent while you are muted. Your browser's microphone indicator stays on while this is on.", cut.Find("[data-k=hint]").TextContent);
        }
    }

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
