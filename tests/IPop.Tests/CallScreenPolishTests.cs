using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.CallVideoUiTests;

namespace IPop.Tests;

/// Call screen polish PR 1 (mockup call-video-ui-polish B + F, css/v6/call-screen.css): on a computer with 1:1 video
/// switched on, the ring card (vx-ring) and the 1:1 call window (vx-dark) are dark with the round button bar. The phone,
/// group calls and the flag-off voice call keep exactly what they had.
[Collection("AvatarPhotos")]
public class CallScreenPolishTests
{
    // ---------- incoming ring ----------

    [Fact]
    public void Flag_on_desktop_ring_is_the_dark_card_with_Decline_Accept_then_the_message_button()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        Ring(calls);
        var cut = ctx.Render<GlobalCallOverlay>();

        var card = cut.Find(".callx-incoming");
        Assert.Contains("vx-ring", card.ClassList);
        Assert.Contains("Incoming call…", card.TextContent);
        Assert.DoesNotContain("voice call", card.TextContent);
        // DOM order = visual order (Decline | Accept, then the full-width message button), so Tab follows what you see.
        Assert.Equal(["Decline", "Accept", "Decline with a message"], cut.FindAll(".callx-incoming-actions > button").Select(b => b.TextContent.Trim()));

        cut.Find(".callx-ghost").Click();
        Assert.Equal("true", cut.Find(".callx-ghost").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll(".vx-ring .callx-replies > button"));
    }

    [Theory]
    [InlineData(false, false)]   // computer, video switched off (server switch / opt-out / no config yet)
    [InlineData(true, true)]     // phone: never the desktop card
    [InlineData(true, false)]
    public void Phone_or_flag_off_ring_is_unchanged(bool phone, bool video)
    {
        using var ctx = Context(phone, out var calls);
        if (video) VideoOn(calls);
        Ring(calls);
        var cut = ctx.Render<GlobalCallOverlay>();

        var card = cut.Find(".callx-incoming");
        Assert.DoesNotContain("vx-ring", card.ClassList);
        Assert.Contains("Incoming voice call…", card.TextContent);
        Assert.Equal(["Decline", "Message", "Accept"], cut.FindAll(".callx-incoming-actions > button").Select(b => b.TextContent.Trim()));
    }

    [Fact]
    public void Ring_card_follows_the_call_state_without_any_parameter_change()
    {
        using var ctx = Context(false, out var calls);
        Ring(calls);
        var cut = ctx.Render<GlobalCallOverlay>();
        Assert.DoesNotContain("vx-ring", cut.Find(".callx-incoming").ClassList);

        VideoOn(calls);                              // the call config (video switch) arrives while it rings
        calls.OnConnectionStateChanged("connecting");   // any StateChanged
        cut.WaitForAssertion(() => Assert.Contains("vx-ring", cut.Find(".callx-incoming").ClassList));
        Assert.Contains("Incoming call…", cut.Find(".callx-incoming").TextContent);

        ctx.Services.GetRequiredService<PhoneState>().OnPhoneChanged(true);   // the window narrows to phone size
        cut.WaitForAssertion(() => Assert.DoesNotContain("vx-ring", cut.Find(".callx-incoming").ClassList));
    }

    // ---------- the 1:1 window ----------

    [Fact]
    public void Flag_on_desktop_call_window_is_dark_and_every_control_has_a_tooltip_name()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        var cut = Rendered(ctx, calls);

        var window = cut.Find(".callx-window");
        Assert.Contains("vx-dark", window.ClassList);
        Assert.Contains("vx-win", window.ClassList);
        // Icon-only bar (short viewport): the label text collapses, data-tip names the button on focus / hover.
        var tips = cut.FindAll(".callx-controls > button").Select(b => b.GetAttribute("data-tip")).Where(t => t != "Add person").ToList();
        Assert.Equal(["Mute", "Camera", "Share", "Audio", "End call"], tips);
        // The label text stays in the DOM (accessible name of the buttons without an aria-label).
        Assert.Equal("Mute", cut.Find(".callx-controls > button").TextContent.Trim());
    }

    [Fact]
    public void Flag_on_desktop_outgoing_ring_is_the_dark_voice_card_with_Cancel()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        var room = ActiveCall() with { Status = CallStatus.Ringing, EstablishedAt = null };
        SetCurrent(calls, room with { CreatorId = room.Participants[0].UserId });
        SetMe(calls, "100");
        var cut = ctx.Render<GlobalCallOverlay>();

        var window = cut.Find(".callx-window");
        Assert.Contains("vx-dark", window.ClassList);
        Assert.DoesNotContain("vx-win", window.ClassList);   // no video UI until the call is answered (cap-first)
        Assert.Equal("Cancel", cut.Find(".callx-ctrl.hangup").GetAttribute("data-tip"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Phone_or_flag_off_call_window_is_not_dark(bool phone, bool video)
    {
        using var ctx = Context(phone, out var calls);
        if (video) VideoOn(calls);
        SetCurrent(calls, ActiveCall());
        var cut = Rendered(ctx, calls);

        Assert.DoesNotContain("vx-dark", cut.Find(".callx-window").ClassList);
    }

    [Fact]
    public void Group_call_window_is_not_dark()
    {
        using var ctx = Context(false, out var calls);
        VideoOn(calls);
        SetCurrent(calls, ActiveCall() with { Kind = CallKind.AdHoc });
        SetMe(calls, "100");
        var cut = ctx.Render<GlobalCallOverlay>();

        Assert.NotEmpty(cut.FindAll(".callx-group-window"));
        Assert.Empty(cut.FindAll(".vx-dark, .vx-ring"));
    }

    // ---------- the stylesheet ----------

    [Fact]
    public void Stylesheet_is_scoped_to_the_dark_classes_and_leaves_the_phone_alone()
    {
        var css = File.ReadAllText(Path.Combine(Root(), "src", "IPop.Web", "wwwroot", "css", "v6", "call-screen.css"));
        // every selector of every rule starts at .callx-window.vx-dark, .callx-incoming.vx-ring or .vx-ring
        var noComments = System.Text.RegularExpressions.Regex.Replace(css, @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.DoesNotContain("m-call-full", noComments);
        Assert.DoesNotContain("backdrop-filter", noComments);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(noComments, @"(?:^|\})\s*([^{}@]+)\{"))
        {
            foreach (var sel in TopLevel(m.Groups[1].Value).Where(s => s.Length > 0))
                Assert.True(sel.StartsWith(".callx-window.vx-dark") || sel.StartsWith(".callx-incoming.vx-ring") || sel.StartsWith(".vx-ring"), sel);
        }
        var index = File.ReadAllText(Path.Combine(Root(), "src", "IPop.Web", "wwwroot", "index.html"));
        Assert.True(index.IndexOf("css/v6/call-screen.css", StringComparison.Ordinal) > index.IndexOf("css/v6/call-float.css", StringComparison.Ordinal));
    }

    // ---------- helpers ----------

    private static void Ring(CallState calls)
    {
        var room = ActiveCall() with { Status = CallStatus.Ringing, EstablishedAt = null };
        var p = room.Participants;
        SetCurrent(calls, room with
        {
            CreatorId = p[1].UserId,
            Participants = [p[0] with { Status = CallParticipantStatus.Invited }, p[1]],
        });
        SetMe(calls, "100");
    }

    private static void SetMe(CallState calls, string nik)
    {
        var auth = (AuthState)typeof(CallState).GetField("_auth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(calls)!;
        var me = System.Text.Json.JsonSerializer.Deserialize<DirectoryEmployeeDto>($$"""{"nik":"{{nik}}","name":"Jane Kurniawan"}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        typeof(AuthState).GetProperty(nameof(AuthState.Me))!.SetValue(auth, me);
    }

    /// Selectors of one rule, split on the commas outside :is(...).
    private static IEnumerable<string> TopLevel(string selectors)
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

    private static string Root() => NotifierLinkTests.RepoRoot();
}
