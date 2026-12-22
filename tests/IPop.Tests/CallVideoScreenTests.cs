using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Xunit;
using static IPop.Tests.CallVideoUiTests;

namespace IPop.Tests;

/// Call screen polish PR 2 (mockup call-video-ui-polish A, C, H; owner: full screen like a Meeting Room): on a computer
/// with 1:1 video on, a camera on either side turns the call into CallVideoScreen (.vx-full), never dragged by
/// call-drag.js. Minimize / Esc go to the existing floating window. The voice card, phone, flag off and their shared
/// screen (PR 4) keep what they had.
[Collection("AvatarPhotos")]
public class CallVideoScreenTests
{
    private static readonly VideoState Capable = new(true, true, false, false, false, false, "user");

    [Fact]
    public void Their_camera_on_opens_the_full_screen_with_top_bar_stage_and_the_button_row()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnConnectionStateChanged("connected");
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);

        var screen = cut.Find(".callx-window.vx-full");
        Assert.Equal("dialog", screen.GetAttribute("role"));
        Assert.Equal("Video call with Jane Kurniawan", screen.GetAttribute("aria-label"));
        Assert.Equal("Jane Kurniawan", cut.Find(".vx-top .vx-name").TextContent);
        Assert.StartsWith("Video call · ", cut.Find(".vx-top .vx-sub").TextContent);
        Assert.Equal("Good connection", cut.Find(".vx-top .vx-net.ok").GetAttribute("aria-label"));
        Assert.Contains("Minimize", cut.Find(".vx-top .vx-min").TextContent);
        Assert.NotNull(cut.Find(".vx-stage.is-full video[data-call-video=remote-camera]"));
        Assert.Empty(cut.FindAll(".vx-stage .vx-nm.avatar-remote-speaker"));   // the name lives in the top bar
        Assert.Empty(cut.FindAll(".callx-resize"));
        Assert.Equal(["Mute", "Camera", "Share", "Audio", "End"], cut.FindAll(".vx-full .callx-controls > button").Select(b => b.TextContent.Trim()).Where(l => l != "Add person"));
        // never handed to call-drag.js (no saved size, no 720 px cap); my tile snaps through call-corners.js
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "ipopCallDrag.attach");
        Assert.NotEmpty(ctx.JSInterop.Invocations["ipopCallCorners.attach"]);
        // it covers the app: modal, Tab kept inside (js trap on the root), focus handed back when it closes
        Assert.Equal("true", screen.GetAttribute("aria-modal"));
        Assert.Single(ctx.JSInterop.Invocations["ipopCallScreen.trap"]);
        cut.Find(".vx-top .vx-min").Click();
        cut.WaitForAssertion(() => Assert.Single(ctx.JSInterop.Invocations["ipopCallScreen.release"]));
    }

    [Fact]
    public void A_low_resolution_picture_gets_a_blur_canvas_and_a_hidden_chip_that_only_the_fit_script_shows()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);

        // the blurred copy sits behind their video, inside the remote block that js/call-fit.js styles
        var remote = cut.Find(".vx-full .vx-stage.is-full .vx-remote");
        var kids = remote.Children.Select(c => c.LocalName + "." + c.ClassName).ToList();
        Assert.True(kids.IndexOf("canvas.vx-fitbg") >= 0 && kids.IndexOf("canvas.vx-fitbg") < kids.IndexOf("video.vx-feed"), string.Join(" ", kids));
        Assert.Equal("true", cut.Find("canvas.vx-fitbg").GetAttribute("aria-hidden"));
        // chip: English text, hidden until the script decides; no "Fill screen" control (owner decision)
        var chip = cut.Find(".vx-top .vx-lowq");
        Assert.True(chip.HasAttribute("hidden"));
        Assert.Equal("Low video quality", chip.TextContent.Trim());
        Assert.Equal("status", chip.GetAttribute("role"));
        Assert.DoesNotContain("Fill screen", cut.Markup);
        // the stage hands itself to the script once, and lets go again on close
        Assert.Single(ctx.JSInterop.Invocations["ipopCallFit.attach"]);
        cut.Find(".vx-top .vx-min").Click();
        cut.WaitForAssertion(() => Assert.Single(ctx.JSInterop.Invocations["ipopCallFit.detach"]));
        // my tile is let go of BEFORE the first await that can drop its reference: it keeps keyboard focus in the screen
        var order = ctx.JSInterop.Invocations.Select(i => i.Identifier).ToList();
        Assert.True(order.IndexOf("ipopCallCorners.detach") >= 0 && order.IndexOf("ipopCallCorners.detach") < order.IndexOf("ipopCallFit.detach"), string.Join(" ", order));
    }

    [Fact]
    public void The_fit_script_is_loaded_and_never_touches_a_shared_screen()
    {
        var web = Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Web", "wwwroot");
        var index = File.ReadAllText(Path.Combine(web, "index.html"));
        Assert.Contains("js/call-fit.js?v=", index);
        // the script only measures the camera stage (is-full); a shared screen never goes through it
        var js = File.ReadAllText(Path.Combine(web, "js", "call-fit.js"));
        Assert.DoesNotContain("remote-screen", js);
        Assert.DoesNotContain("filter: blur", js);   // never a CSS blur on a full-screen layer
    }

    [Fact]
    public void My_camera_off_keeps_my_tile_as_my_avatar_so_nothing_jumps()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);

        var self = cut.Find(".vx-full .vx-self");
        Assert.Contains("off", self.ClassList);
        Assert.Equal("0", self.GetAttribute("tabindex"));
        Assert.Equal("movable", self.GetAttribute("aria-roledescription"));
        Assert.Empty(self.QuerySelectorAll("video"));

        calls.OnVideoState(Capable with { PeerCameraOn = true, CameraOn = true });
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".vx-full .vx-self:not(.off) video.mirror[data-call-video=local-camera]")));
    }

    [Fact]
    public void Their_mic_off_shows_in_the_top_bar_and_on_the_picture()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        var room = ActiveCall();
        SetCurrent(calls, room with { Participants = [room.Participants[0] with { IsMuted = true }, room.Participants[1]] });
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);

        Assert.EndsWith("'s microphone is off", cut.Find(".vx-top .vx-mic").GetAttribute("aria-label"));
        Assert.EndsWith(" is muted", cut.Find(".vx-chip").TextContent);

        calls.OnVideoState(Capable with { CameraOn = true });   // their camera off: the badge moves onto their avatar
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".vx-avbig .vx-avmute")));
        Assert.EndsWith("'s camera is off", cut.Find(".vx-off").TextContent);
        Assert.Empty(cut.FindAll(".vx-chip"));
    }

    [Fact]
    public void Minimize_and_Esc_go_to_the_floating_window_but_Esc_first_closes_the_Audio_menu()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);

        // Esc on the screen (no menu open) minimizes to the floating window
        cut.Find(".vx-full").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".mx-float.vx-call-float")));
        Assert.Empty(cut.FindAll(".vx-full"));

        cut.Find(".mx-float .fx[aria-label='Back to call']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".vx-full")));
        cut.Find(".vx-top .vx-min").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".mx-float.vx-call-float")));
        cut.Find(".mx-float .fx[aria-label='Back to call']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".vx-full")));

        // the Audio menu is open: Esc is the menu's; the same key press that closed it never also minimizes
        cut.Find(".vx-full .callx-audio").Click();
        cut.Find(".vx-full").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.NotEmpty(cut.FindAll(".vx-full"));
        cut.Find(".vx-full .callx-audio").Click();   // closed
        cut.Find(".vx-full").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.NotEmpty(cut.FindAll(".vx-full"));   // (a later, separate Esc minimizes again: real-browser run)
    }

    [Fact]
    public void Last_camera_off_returns_to_the_small_card_after_the_grace()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);
        Assert.NotEmpty(cut.FindAll(".vx-full"));

        calls.OnVideoState(Capable);
        cut.Render();
        Assert.NotEmpty(cut.FindAll(".vx-full"));   // no jump: still full right after the camera went off
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".vx-full")), TimeSpan.FromSeconds(4));
        var card = cut.Find(".callx-window");
        Assert.Contains("vx-dark", card.ClassList);
        Assert.DoesNotContain("vx-vid", card.ClassList);
        Assert.Equal(TimeSpan.FromSeconds(1.5), GlobalCallOverlay.VideoGrace);
    }

    [Theory]
    [InlineData("reconnecting", "Reconnecting…", "warn")]
    [InlineData("failed", "Audio couldn't connect", "bad")]
    public void Reconnecting_and_failed_show_the_layer_and_the_chip(string state, string title, string chip)
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        calls.OnConnectionStateChanged(state);
        var cut = Rendered(ctx, calls);

        Assert.Equal(title, cut.Find(".vx-overlay h3").TextContent);
        Assert.Contains(chip, cut.Find(".vx-top .vx-net").ClassList);
        Assert.Equal(state == "failed", cut.FindAll(".vx-overlay .callx-reconnect").Count == 1);
        Assert.Empty(cut.FindAll(".vx-notes .callx-reconnect"));   // one Reconnect, on the layer
    }

    [Fact]
    public void Unstable_link_is_a_word_in_the_chip_not_only_a_colour()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        calls.OnConnectionStateChanged("connected");
        calls.OnQualityChanged("fair");
        var cut = Rendered(ctx, calls);

        Assert.Equal("Unstable", cut.Find(".vx-top .vx-net.fair").TextContent.Trim());
        Assert.Contains("a little unstable", cut.Find(".vx-notes .callx-weak").TextContent);
    }

    [Fact]
    public void Their_share_starting_and_stopping_only_swaps_the_stage_never_the_screen()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        var cut = Rendered(ctx, calls);
        Assert.NotNull(cut.Find(".vx-full .vx-stage.is-full:not(.is-share)"));

        calls.OnVideoState(Capable with { PeerCameraOn = true, PeerSharing = true });
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".vx-full .vx-stage.is-share")));
        Assert.NotNull(cut.Find(".vx-thumbs .vx-th video[data-call-video=remote-camera]"));
        calls.OnVideoState(Capable with { PeerCameraOn = true });
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".vx-full .vx-stage.is-full:not(.is-share)")));
        // the same screen all along: opened (focus trap) once, never closed in between
        Assert.Single(ctx.JSInterop.Invocations["ipopCallScreen.trap"]);
        Assert.Empty(ctx.JSInterop.Invocations["ipopCallScreen.release"]);
    }

    [Fact]
    public void Their_share_with_both_cameras_off_is_the_big_screen_with_small_avatars_then_the_card_after_it_stops()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { PeerSharing = true });
        var cut = Rendered(ctx, calls);

        Assert.NotNull(cut.Find(".vx-full .is-share video[data-call-video=remote-screen]"));
        Assert.Equal(2, cut.FindAll(".vx-thumbs .vx-th.off .callx-avatar").Count);
        calls.OnVideoState(Capable);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".vx-full")), TimeSpan.FromSeconds(4));
        Assert.Contains("vx-dark", cut.Find(".callx-window").ClassList);
    }

    [Theory]
    [InlineData(true, true, false)]    // phone: its own full-bleed screen (m-call-full), not this one
    [InlineData(false, false, false)]  // flag off: no video at all
    public void Phone_and_flag_off_never_open_it(bool phone, bool video, bool share)
    {
        using var ctx = Context(phone, out var calls);
        if (video) VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        calls.OnVideoState(Capable with { Enabled = video, PeerCameraOn = true, PeerSharing = share });
        var cut = Rendered(ctx, calls);

        Assert.Empty(cut.FindAll(".vx-full"));
        Assert.NotEmpty(cut.FindAll(".callx-window"));
    }

    [Fact]
    public void Stylesheet_only_reaches_the_full_screen_and_has_no_blur_over_the_video()
    {
        var web = Path.Combine(NotifierLinkTests.RepoRoot(), "src", "IPop.Web", "wwwroot");
        var css = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(web, "css", "v6", "call-fullscreen.css")), @"/\*.*?\*/", "",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.DoesNotContain("backdrop-filter", css);
        Assert.DoesNotContain("m-call-full", css);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(css, @"(?:^|\})\s*([^{}@]+)\{"))
            foreach (var sel in Split(m.Groups[1].Value))
                Assert.True(sel.StartsWith(".callx-window.vx-full") || sel.StartsWith("body:has(.callx-window.vx-full)") || sel.StartsWith("body.vx-full-open") || sel is "from" or "to", sel);
        var index = File.ReadAllText(Path.Combine(web, "index.html"));
        Assert.True(index.IndexOf("css/v6/call-fullscreen.css", StringComparison.Ordinal) > index.IndexOf("css/v6/call-screen.css", StringComparison.Ordinal));
        Assert.Contains("js/call-corners.js?v=", index);
    }

    private static IEnumerable<string> Split(string selectors)
    {
        var depth = 0; var start = 0;
        for (var i = 0; i < selectors.Length; i++)
        {
            if (selectors[i] == '(') depth++;
            else if (selectors[i] == ')') depth--;
            else if (selectors[i] == ',' && depth == 0) { yield return selectors[start..i].Trim(); start = i + 1; }
        }
        yield return selectors[start..].Trim();
    }
}
