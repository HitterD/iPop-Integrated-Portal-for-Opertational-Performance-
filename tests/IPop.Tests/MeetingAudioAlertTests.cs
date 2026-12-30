using Bunit;
using IPop.Application.Calls;
using IPop.Web.Components.Calls;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Xunit;

namespace IPop.Tests;

/// The line about sound in a Meeting Room (blocked sound, a microphone that failed or gives nothing) and the prep screen's
/// microphone and speaker tests. The detection is JS (tests/meeting-mic.test.cjs); this is what is said and what is asked.
public class MeetingAudioAlertTests
{
    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private static (BunitContext Ctx, MeetingRoomState Rooms, ToastService Toasts) Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new Offline()) { BaseAddress = new Uri("http://localhost/") };
        var js = ctx.JSInterop.JSRuntime;
        var auth = new AuthState(http, js);
        var calls = new CallState(auth, http, js);
        var toasts = new ToastService();
        var rooms = new MeetingRoomState(auth, js, calls, toasts);
        ctx.Services.AddSingleton(calls);
        ctx.Services.AddSingleton(new PhoneState(js));
        ctx.Services.AddSingleton(toasts);
        ctx.Services.AddSingleton(rooms);
        rooms.SetForTest(new("kalosi", "Kalosi", "qa-alert-kalosi", "ws://localhost:1", "t", true, "me"));
        return (ctx, rooms, toasts);
    }

    [Theory]
    [InlineData("dismissed", "isn't allowed yet", "choose Allow")]
    [InlineData("denied", "is blocked", "allow Microphone")]
    [InlineData("system", "computer blocks", "privacy settings")]
    [InlineData("none", "No microphone found", "Plug in")]
    [InlineData("busy", "in use", "Teams or Zoom")]
    [InlineData("something new", "couldn't start", "Meeting settings")]
    public async Task A_failed_microphone_says_the_cause_the_fix_and_Try_again_asks_for_it_again(string code, string cause, string fix)
    {
        var (ctx, rooms, _) = Context();
        using var _c = ctx;
        ctx.JSInterop.Setup<bool>("ipopRooms.setMic", _ => true).SetResult(true);
        var cut = ctx.Render<MeetingAudioAlert>();
        Assert.Empty(cut.FindAll(".mx-alert"));

        await cut.InvokeAsync(() => rooms.OnMicProblem(code));
        Assert.Contains(cause, cut.Find(".mx-alert b").TextContent);
        Assert.Contains(fix, cut.Find(".mx-alert small").TextContent);

        cut.Find(".mx-alert .mx-un").Click();
        Assert.Equal(true, Assert.Single(ctx.JSInterop.Invocations["ipopRooms.setMic"]).Arguments[0]);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".mx-alert")));
        Assert.True(rooms.MicOn);
    }

    [Fact]
    public async Task While_the_browser_asks_a_second_press_does_not_ask_twice()
    {
        var (ctx, rooms, _) = Context();
        using var _c = ctx;
        var asked = ctx.JSInterop.Setup<bool>("ipopRooms.setMic", _ => true);
        var cut = ctx.Render<MeetingAudioAlert>();
        var first = rooms.ToggleMicAsync();
        await cut.InvokeAsync(() => rooms.OnMicProblem("asking"));
        Assert.Contains("choose Allow", cut.Find(".mx-alert small").TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(cut.FindAll(".mx-alert .mx-un"));
        await rooms.ToggleMicAsync();
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.setMic"]);
        asked.SetResult(true);
        await first;
        Assert.True(rooms.MicOn);
    }

    [Fact]
    public async Task A_silent_microphone_offers_another_one_and_stays_closed_once_dismissed()
    {
        var (ctx, rooms, _) = Context();
        using var _c = ctx;
        var choose = 0;
        var cut = ctx.Render<MeetingAudioAlert>(p => p.Add(x => x.OnChooseMic, EventCallback.Factory.Create(this, () => choose++)));
        await cut.InvokeAsync(() => rooms.OnMicProblem("silent"));
        cut.Find(".mx-alert .mx-un").Click();
        Assert.Equal(1, choose);
        cut.Find(".mx-alert .x").Click();
        Assert.Empty(cut.FindAll(".mx-alert"));
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.dismissMicProblem"]);
    }

    [Fact]
    public async Task Blocked_sound_comes_first_and_the_button_turns_it_on()
    {
        var (ctx, rooms, _) = Context();
        using var _c = ctx;
        var cut = ctx.Render<MeetingAudioAlert>();
        await cut.InvokeAsync(() => { rooms.OnMicProblem("denied"); rooms.OnSoundBlocked(true); });
        Assert.Contains("can't hear the others", Assert.Single(cut.FindAll(".mx-alert b")).TextContent);
        cut.Find(".mx-alert .mx-un").Click();
        Assert.Single(ctx.JSInterop.Invocations["ipopRooms.resumeSound"]);
        await cut.InvokeAsync(() => rooms.OnSoundBlocked(false));
        Assert.Contains("is blocked", cut.Find(".mx-alert b").TextContent);
    }

    [Fact]
    public async Task Minimized_the_problem_is_a_toast_once()
    {
        var (ctx, rooms, toasts) = Context();
        using var _c = ctx;
        var cut = ctx.Render<MeetingAudioAlert>();
        rooms.Minimized = true;
        await cut.InvokeAsync(() => { rooms.OnMicProblem("busy"); rooms.OnRoomPeople([]); });
        Assert.Contains("in use", Assert.Single(toasts.Active).Message);
    }

    // ── prep screen ──

    [Fact]
    public void Prep_starts_with_microphone_and_camera_off_and_asks_for_neither()
    {
        var (ctx, _, _) = Context();
        using var _c = ctx;
        var cut = ctx.Render<MeetingPrepDevices>();
        Assert.False(cut.Instance.MicOn);
        Assert.False(cut.Instance.CameraOn);
        Assert.Equal(["false", "false"], cut.FindAll(".ml-round").Select(b => b.GetAttribute("aria-pressed")));
        Assert.Empty(ctx.JSInterop.Invocations["ipopAudio.startMicTest"]);
        Assert.Empty(ctx.JSInterop.Invocations["ipopMeetingPrep.start"]);
        Assert.Single(ctx.JSInterop.Invocations["ipopCallDevices.preview"]);
    }

    [Fact]
    public void Prep_microphone_that_fails_stays_off_and_says_why_with_Try_again()
    {
        var (ctx, _, _) = Context();
        using var _c = ctx;
        var js = new PrepJs(ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton<IJSRuntime>(js);
        js.Mic = """{"ok":false,"why":"busy"}""";
        var cut = ctx.Render<MeetingPrepDevices>();
        cut.FindAll(".ml-round")[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("in use", cut.Find(".ml-note .bad").TextContent));
        Assert.False(cut.Instance.MicOn);

        js.Mic = """{"ok":true,"label":"Mic"}""";
        cut.Find(".ml-note .ml-mini").Click();
        cut.WaitForAssertion(() => Assert.True(cut.Instance.MicOn));
        js.Level = 0.4;
        cut.WaitForAssertion(() => Assert.Contains("We can hear you.", cut.Find(".ml-note .ok").TextContent), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Prep_speaker_test_plays_and_says_what_to_do_when_nothing_is_heard()
    {
        var (ctx, _, _) = Context();
        using var _c = ctx;
        var js = new PrepJs(ctx.JSInterop.JSRuntime);
        ctx.Services.AddSingleton<IJSRuntime>(js);
        var cut = ctx.Render<MeetingPrepDevices>();
        cut.FindAll(".ml-mini").Single(b => b.TextContent.Contains("Test speaker")).Click();
        cut.WaitForAssertion(() => Assert.Contains("Heard three tones?", cut.Markup));
        js.Tone = """{"ok":false}""";
        cut.FindAll(".ml-mini").Single(b => b.TextContent.Contains("Test speaker")).Click();
        cut.WaitForAssertion(() => Assert.Contains("couldn't play", cut.Markup));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prep_microphones_changed_quickly_leave_one_open_the_last_and_none_after_leaving(bool leave)
    {
        var (ctx, _, _) = Context();
        using var _c = ctx;
        var js = new PrepJs(ctx.JSInterop.JSRuntime) { Devices = """{"inputs":[{"id":"","label":"Default - A"},{"id":"b","label":"B"},{"id":"c","label":"C"}],"outputs":[],"inputId":"","outputId":""}""" };
        ctx.Services.AddSingleton<IJSRuntime>(js);
        var cut = ctx.Render<MeetingPrepDevices>();
        cut.FindAll(".ml-round")[0].Click();
        cut.WaitForAssertion(() => Assert.True(cut.Instance.MicOn));

        js.Hold = new();                                             // the next ones open slowly
        var select = cut.FindComponents<IPop.Web.Components.AppSelect>()[0].Instance;
        var first = cut.InvokeAsync(() => select.ValueChanged.InvokeAsync("b"));
        var second = cut.InvokeAsync(() => select.ValueChanged.InvokeAsync("c"));
        await cut.InvokeAsync(() => { });                            // both picks have run: the calls above only queue while the screen is busy
        cut.WaitForAssertion(() => Assert.Equal(["", "b"], js.Asked));   // not two at once
        if (leave) await cut.InvokeAsync(() => cut.Instance.ReleaseAsync());
        js.Hold.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(leave ? ["", "b"] : ["", "b", "c"], js.Asked);
        Assert.Equal(!leave, js.Open);
    }

    /// Answers the prep screen's private records from JSON; everything else goes to bUnit.
    private sealed class PrepJs(IJSRuntime inner) : IJSRuntime
    {
        public string Mic = """{"ok":true}""", Tone = """{"ok":true}""";
        public double Level;
        public string? Devices;
        public TaskCompletionSource? Hold;
        /// The microphones asked for, and whether one is open (a new test closes the one before it, like webrtc-audio.js).
        public List<string> Asked { get; } = [];
        public bool Open { get; private set; }
        private async ValueTask<T> StartAsync<T>(string id)
        {
            Asked.Add(id);
            if (Hold is { } hold) await hold.Task;
            Open = true;
            return System.Text.Json.JsonSerializer.Deserialize<T>(Mic, Web)!;
        }
        private ValueTask<T> Stop<T>() { Open = false; return default; }
        private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

        public ValueTask<T> InvokeAsync<T>(string id, object?[]? args) => InvokeAsync<T>(id, default, args);
        public ValueTask<T> InvokeAsync<T>(string id, CancellationToken ct, object?[]? args) => id switch
        {
            "ipopAudio.startMicTest" => StartAsync<T>((string)args![0]!),
            "ipopAudio.stopMicTest" => Stop<T>(),
            "ipopCallDevices.describe" when Devices is not null => new(System.Text.Json.JsonSerializer.Deserialize<T>(Devices, Web)!),
            "ipopAudio.playTestTone" => new(System.Text.Json.JsonSerializer.Deserialize<T>(Tone, Web)!),
            "ipopAudio.getLevels" => new(System.Text.Json.JsonSerializer.Deserialize<T>($$"""{"test":{{Level.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""", Web)!),
            _ => inner.InvokeAsync<T>(id, ct, args),
        };
    }
}
