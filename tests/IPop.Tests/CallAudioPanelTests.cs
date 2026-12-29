using System.Net;
using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The "Audio" control of every call screen (ui/calls-mobile): the button, the phone bottom sheet / desktop dropdown, and what
/// they list. The selection itself lives in js/call-devices.js (tests/call-audio-memory.test.cjs); this is only what is drawn.
[Collection("AvatarPhotos")]
public class CallAudioPanelTests
{
    private static AudioDevice D(string id, string label) => new(id, label);

    private static AudioPanel Web(string? outputId = "", string? inputId = "") => new(
        [D("", "Default - Speakers A"), D("usb", "Jabra Evolve2 65"), D("bt", "Galaxy Buds2 Pro")],
        [D("", "Default - Speakers A"), D("usb-out", "Jabra Evolve2 65"), D("bt-out", "Galaxy Buds2 Pro")],
        inputId, outputId);

    [Fact]
    public void Web_rows_say_what_is_default_headset_or_bluetooth_and_tick_the_one_in_use()
    {
        var rows = Web(outputId: "usb-out").SpeakerRows();
        Assert.Equal(["Speakers A", "Jabra Evolve2 65", "Galaxy Buds2 Pro"], rows.Select(r => r.Title));
        Assert.Equal(["Default", "Headset", "Bluetooth"], rows.Select(r => r.Sub));
        Assert.Equal(["volume-2", "headphones", "bluetooth"], rows.Select(r => r.Icon));
        Assert.Equal([false, true, false], rows.Select(r => r.On));
        Assert.Equal("headphones", Web(outputId: "usb-out").Icon);
    }

    [Fact]
    public void Default_is_ticked_when_nothing_was_picked()
    {
        var p = Web(outputId: null, inputId: null);
        Assert.True(p.SpeakerRows()[0].On);
        Assert.True(p.MicrophoneRows()[0].On);
        Assert.Equal("volume-2", p.Icon);
    }

    [Fact]
    public void Native_routes_replace_the_browser_list_and_name_the_phone_outputs()
    {
        var p = new AudioPanel([D("", "Mic")], [], Platform: "native", Routes:
        [
            new("earpiece", "earpiece", "Phone earpiece", false), new("speaker", "speaker", "Phone speaker", true),
            new("bluetooth:1", "bluetooth", "Galaxy Buds2 Pro", false),
        ]);
        var rows = p.SpeakerRows();
        Assert.Equal(["Earpiece", "Speaker", "Galaxy Buds2 Pro"], rows.Select(r => r.Title));
        Assert.Equal(["earpiece", "speaker", "bluetooth:1"], rows.Select(r => r.Value));
        Assert.Equal([null, null, "Bluetooth"], rows.Select(r => r.Sub));
        Assert.Equal("volume-2", p.Icon);
        Assert.Equal("Speaker", p.Summary);
        Assert.Equal("phone", new AudioPanel([], [], Routes: [new("earpiece", "earpiece", "e", true)]).Icon);
        Assert.Equal("bluetooth", new AudioPanel([], [], Routes: [new("bluetooth:1", "bluetooth", "b", true)]).Icon);
        Assert.Equal("headphones", new AudioPanel([], [], Routes: [new("headset:1", "headset", "h", true)]).Icon);
    }

    [Fact]
    public void Iphone_and_browsers_without_setSinkId_have_no_speaker_rows()
    {
        var ios = new AudioPanel([D("", "iPhone Microphone")], [], OutputSupported: false, Platform: "ios");
        Assert.Empty(ios.SpeakerRows());
        Assert.True(ios.IsIos);
        Assert.Equal("volume-2", ios.Icon);
        Assert.Empty(new AudioPanel([], [], OutputSupported: false).SpeakerRows());
        // A browser that can choose, but lists no speakers (Chrome on Android): one row, the system default.
        var one = new AudioPanel([D("", "Mic")], []).SpeakerRows();
        Assert.Equal("System default", Assert.Single(one).Title);
        Assert.True(one[0].On);
    }

    [Fact]
    public void Switched_toast_icon_follows_where_the_sound_went()
    {
        Assert.Equal("bluetooth", AudioPanel.ToastIcon("Switched to Galaxy Buds2 Pro"));
        Assert.Equal("headphones", AudioPanel.ToastIcon("Switched to Jabra Evolve2 65"));
        Assert.Equal("phone", AudioPanel.ToastIcon("Switched to Phone earpiece"));
        Assert.Equal("volume-2", AudioPanel.ToastIcon("Switched to the default speaker"));
    }

    // ── what is drawn ───────────────────────────────────────────────────────────

    [Fact]
    public void Phone_call_has_Audio_instead_of_Devices_and_opens_a_sheet()
    {
        using var ctx = Context(true, Web(outputId: "usb-out"), out var calls);
        SetCurrent(calls, ActiveCall());
        var cut = Rendered(ctx, calls);

        var labels = cut.FindAll(".callx-controls > button").Select(b => b.TextContent.Trim()).ToList();
        Assert.Equal(["Mute", "Audio", "End"], labels.Where(l => l != "Add person"));   // no Camera while 1:1 video is switched off (default)
        Assert.DoesNotContain("Devices", labels);
        var audio = cut.Find(".callx-audio");
        Assert.Equal("Audio, Jabra Evolve2 65", audio.GetAttribute("aria-label"));
        Assert.Equal("false", audio.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".callx-audio-sheet"));

        audio.Click();
        var sheet = cut.Find(".callx-audio-sheet");
        Assert.Contains("Speaker", sheet.TextContent);
        Assert.Contains("Microphone", sheet.TextContent);
        var ticked = sheet.QuerySelectorAll("[role=radio][aria-checked=true]").Select(r => r.TextContent.Trim()).ToList();
        Assert.Contains(ticked, t => t.StartsWith("Jabra Evolve2 65") && t.Contains("Headset"));
        Assert.Empty(cut.FindAll(".callx-audio-pop"));
        Assert.Equal("true", cut.Find(".callx-audio").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void Picking_a_speaker_or_microphone_goes_to_the_device_module_and_a_failure_is_told()
    {
        using var ctx = Context(true, Web(), out var calls);
        SetCurrent(calls, ActiveCall());
        ctx.JSInterop.Setup<bool>("ipopCallDevices.setOutput", "usb-out").SetResult(true);
        ctx.JSInterop.Setup<bool>("ipopCallDevices.setInput", "bt").SetResult(false);
        var cut = Rendered(ctx, calls);
        cut.Find(".callx-audio").Click();

        cut.FindAll(".callx-audio-sheet [aria-label=Speaker] [role=radio]")[1].Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopCallDevices.setOutput"]);

        var micRows = cut.FindAll(".callx-audio-sheet [aria-label=Microphone] [role=radio]");
        Assert.True(micRows.Count == 3, cut.Markup);
        micRows[2].Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopCallDevices.setInput"]);
        Assert.Contains(ctx.Services.GetRequiredService<ToastService>().Active, t => t.Message.Contains("microphone can't be used"));
    }

    [Fact]
    public void Native_route_is_set_through_the_route_call_not_the_browser_output()
    {
        var native = new AudioPanel([D("", "Mic")], [], Platform: "native", Routes:
            [new("earpiece", "earpiece", "Phone earpiece", true), new("speaker", "speaker", "Phone speaker", false)]);
        using var ctx = Context(true, native, out var calls);
        SetCurrent(calls, ActiveCall());
        ctx.JSInterop.Setup<bool>("ipopCallDevices.setRoute", "speaker").SetResult(true);
        var cut = Rendered(ctx, calls);
        cut.Find(".callx-audio").Click();
        cut.FindAll(".callx-audio-sheet [aria-label=Speaker] [role=radio]")[1].Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopCallDevices.setRoute"]);
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallDevices.setOutput"]);
    }

    [Fact]
    public void Iphone_shows_the_Control_Center_note_as_a_row_that_is_not_a_button()
    {
        var ios = new AudioPanel([D("", "iPhone Microphone")], [], "", "", false, "ios");
        using var ctx = Context(true, ios, out var calls);
        SetCurrent(calls, ActiveCall());
        var cut = Rendered(ctx, calls);
        cut.Find(".callx-audio").Click();

        var group = cut.Find(".callx-audio-sheet [aria-label=Speaker], .callx-audio-sheet .ph-group");
        var row = cut.Find(".callx-audio-sheet .ph-row.is-static");
        Assert.Contains("Change output from Control Center", row.TextContent);
        Assert.Equal("DIV", row.TagName);
        Assert.Equal("true", row.GetAttribute("aria-disabled"));
        Assert.Empty(group.QuerySelectorAll("[role=radio]"));
        Assert.Contains("Used until this call ends.", cut.Find(".callx-audio-sheet .ph-note").TextContent);
    }

    [Fact]
    public void Desktop_opens_a_dropdown_above_the_button_and_Escape_closes_it()
    {
        using var ctx = Context(false, Web(), out var calls);
        SetCurrent(calls, ActiveCall());
        var cut = Rendered(ctx, calls);
        cut.Find(".callx-audio").Click();

        Assert.Empty(cut.FindAll(".callx-audio-sheet"));
        Assert.Contains("has-audio-pop", cut.Find(".callx-window").ClassName);
        Assert.Contains("The next one starts on your computer's default.", cut.Find(".callx-controls .callx-audio-pop").TextContent);
        Assert.Equal(6, cut.FindAll(".callx-audio-pop [role=radio]").Count);

        // keyboard: focus moves into the dropdown when it opens and back to the Audio button when it closes
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations["ipop.focusById"], i => (string?)i.Arguments[0] == "call-audio-pop"));
        Assert.Equal("call-audio-pop", cut.Find(".callx-audio-pop").Id);

        cut.Find(".callx-audio-scrim").Click();
        Assert.Empty(cut.FindAll(".callx-audio-pop"));
        Assert.DoesNotContain("has-audio-pop", cut.Find(".callx-window").ClassName);
        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations["ipop.focusById"], i => (string?)i.Arguments[0] == "call-audio-btn"));
        Assert.Equal("call-audio-btn", cut.Find(".callx-audio").Id);
    }

    [Fact]
    public void Meeting_dock_has_Audio_between_Camera_and_Share_and_the_sheet_sits_outside_the_dock()
    {
        using var ctx = Context(true, Web(), out _);
        ctx.Services.GetRequiredService<MeetingRoomState>().SetForTest(new("kalosi", "Kalosi", "qa-audio-kalosi", "ws://localhost:1", "t", true, "me"));
        var cut = ctx.Render<MeetingRoomOverlay>();

        var ids = cut.FindAll(".mr-dock > button").Select(b => b.ClassName!.Split(' ').First(c => c.StartsWith("mr-") && c != "mr-ctl")).ToList();
        Assert.True(ids.IndexOf("mr-cam") < ids.IndexOf("mr-audio") && ids.IndexOf("mr-audio") < ids.IndexOf("mr-share-btn"));

        cut.Find(".mr-audio").Click();
        Assert.NotEmpty(cut.FindAll(".callx-audio-sheet"));
        Assert.Empty(cut.FindAll(".mr-dock .callx-audio-sheet"));
        cut.Find(".callx-audio-sheet .ph-txtb").Click();
        Assert.Empty(cut.FindAll(".callx-audio-sheet"));
    }

    /// The overlay closes its panels when it first sees a call (a new call starts clean); let that happen before the test opens one.
    private static IRenderedComponent<GlobalCallOverlay> Rendered(BunitContext ctx, CallState calls)
    {
        var cut = ctx.Render<GlobalCallOverlay>();
        calls.OnDevicesChanged();
        cut.WaitForState(() => cut.FindAll(".callx-audio").Count == 1);
        return cut;
    }

    private static CallRoomDto ActiveCall() => new(
        Guid.NewGuid(), CallKind.User, CallStatus.Active, null, Guid.NewGuid(),
        DateTime.UtcNow, DateTime.UtcNow, null, null,
        [
            new CallParticipantDto(Guid.NewGuid(), "100", "Jane Kurniawan", CallParticipantStatus.Accepted, false, false, null),
            new CallParticipantDto(Guid.NewGuid(), "200", "Budi Santoso", CallParticipantStatus.Accepted, false, false, null),
        ]);

    private static void SetCurrent(CallState calls, CallRoomDto room) =>
        typeof(CallState).GetProperty(nameof(CallState.Current))!.SetValue(calls, room);

    private static BunitContext Context(bool phone, AudioPanel panel, out CallState calls)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.Setup<AudioPanel>("ipopCallDevices.describe").SetResult(panel);
        var http = new HttpClient(new NotFound()) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        calls = new CallState(auth, http, js);
        var phoneState = new PhoneState(js);
        phoneState.OnPhoneChanged(phone);
        var toasts = new ToastService();
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(phoneState);
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(new ConfirmService());
        ctx.Services.AddSingleton(new MeetingRoomState(auth, js, calls, toasts));
        ctx.Services.AddScoped<PhotoViewerState>();
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
