using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Web.Components;
using IPop.Web.Components.Mail;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace IPop.Tests;

/// The shared recipient combobox (Mail composer, News, Projects, Admin, Calls).
public class AppMemberPickerTests
{
    /// Answers /api/directory/member-search with one row named after the query.
    private sealed class SearchHandler : HttpMessageHandler
    {
        public int Calls;
        /// When set, the answer for this query waits until <see cref="Release"/>, so a test can act while it is in flight.
        public string? HoldFor;
        private readonly TaskCompletionSource held = new();

        /// Released from a thread of its own, which has no SynchronizationContext: the handler and HttpClient then run
        /// inline, so the picker's continuation is already queued on the renderer's dispatcher when this returns.
        public void Release()
        {
            var thread = new Thread(() => held.TrySetResult());
            thread.Start();
            thread.Join();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["q"] ?? "";
            if (q == HoldFor) await held.Task.ConfigureAwait(false);
            var rows = new[] { new MemberSearchRow("NIK-" + q, "Person " + q, "Staff", "IT") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(rows) };
        }
    }

    private static BunitContext NewContext(SearchHandler handler)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(new AuthState(http, ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(http);
        return ctx;
    }

    [Fact]
    public void Enter_picks_the_current_result_then_clears_the_box()
    {
        using var ctx = NewContext(new SearchHandler());
        var picked = new List<MemberSearchRow?>();
        var cut = ctx.Render<AppMemberPicker>(p => p.Add(c => c.ValueChanged, (MemberSearchRow? r) => picked.Add(r)));

        cut.Find("input").Input("budi");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".member-picker-opt")));

        cut.Find("input").KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            var row = Assert.Single(picked);
            Assert.Equal("NIK-budi", row!.Nik);
            Assert.Equal("", cut.Find("input").GetAttribute("value"));
            Assert.Empty(cut.FindAll(".member-picker-opt"));
        });
    }

    /// The picker on a fake clock. Nothing here sleeps on a real timer or waits against a deadline, so a slow or busy
    /// machine only makes it slower (CI once ran past the 30 s WaitForAssertion limit).
    private sealed class Typing : IDisposable
    {
        public readonly SearchHandler Handler = new();
        public readonly List<MemberSearchRow?> Picked = [];
        private readonly FakeTimeProvider clock = new();
        private readonly BunitContext ctx;
        public readonly IRenderedComponent<AppMemberPicker> Cut;

        public Typing()
        {
            ctx = NewContext(Handler);
            Cut = ctx.Render<AppMemberPicker>(p => p
                .Add(c => c.Clock, clock)
                .Add(c => c.ValueChanged, (MemberSearchRow? r) => Picked.Add(r)));
        }

        /// The lists handed back to ipop.closePopup (the call made when the picker goes away).
        public object?[] PopupsReturned() => [.. ctx.JSInterop.Invocations["ipop.closePopup"].SelectMany(i => i.Arguments)];

        public void Type(string text) => Cut.Find("input").Input(text);
        /// Awaited: KeyDown alone returns while the key is still queued if the dispatcher is busy, as it can be just
        /// after <see cref="Release"/>.
        public Task Enter() => Cut.Find("input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        public string[] Options() => [.. Cut.FindAll(".member-picker-opt .n").Select(n => n.TextContent.Trim())];

        /// Ends the debounce on the renderer's dispatcher, so the search starts (and, unless held, renders) inline.
        public Task Debounce() => Cut.InvokeAsync(() => clock.Advance(TimeSpan.FromMilliseconds(180)));

        /// Lets the held answer in and waits until the picker has handled it.
        public Task Release()
        {
            Handler.Release();
            return Cut.InvokeAsync(() => { });
        }

        public void Dispose() => ctx.Dispose();
    }

    [Fact]
    public async Task Starting_a_new_query_drops_stale_results_and_Enter_waits_for_fresh_ones()
    {
        using var t = new Typing();
        t.Handler.HoldFor = "bud";

        t.Type("bu");
        await t.Debounce();
        Assert.Equal(["Person bu"], t.Options());

        // Typing more: the "bu" suggestions disappear at once, and Enter must not pick the old "Person bu",
        // neither during the debounce nor while the "bud" search is in flight.
        t.Type("bud");
        Assert.Empty(t.Options());
        await t.Enter();
        await t.Debounce();
        Assert.Equal(2, t.Handler.Calls);
        await t.Enter();
        Assert.Empty(t.Options());
        Assert.Empty(t.Picked);

        await t.Release();
        Assert.Equal(["Person bud"], t.Options());
        await t.Enter();
        Assert.Equal("NIK-bud", Assert.Single(t.Picked)!.Nik);
    }

    [Fact]
    public async Task A_late_answer_for_an_earlier_query_never_replaces_the_newer_results()
    {
        using var t = new Typing();
        t.Handler.HoldFor = "bud";

        t.Type("bud");
        await t.Debounce();
        t.Type("budi");
        await t.Debounce();
        Assert.Equal(["Person budi"], t.Options());

        await t.Release();
        Assert.Equal(["Person budi"], t.Options());
        await t.Enter();
        Assert.Equal("NIK-budi", Assert.Single(t.Picked)!.Nik);
    }

    [Fact]
    public void Escape_clears_the_typed_text_and_the_suggestions()
    {
        using var ctx = NewContext(new SearchHandler());
        var cut = ctx.Render<AppMemberPicker>(p => p.Add(c => c.ValueChanged, (MemberSearchRow? _) => { }));

        cut.Find("input").Input("sari");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".member-picker-opt")));

        cut.Find("input").KeyDown("Escape");

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("", cut.Find("input").GetAttribute("value"));
            Assert.Empty(cut.FindAll(".member-picker-opt"));
        });
    }

    private static async Task<Typing> Opened()
    {
        var t = new Typing();
        t.Type("budi");
        await t.Debounce();
        Assert.Equal(["Person budi"], t.Options());
        return t;
    }

    [Fact]
    public async Task Escape_from_the_browser_closes_the_list_and_keeps_the_picker()
    {
        using var t = await Opened();
        await t.Cut.InvokeAsync(t.Cut.Instance.CloseSuggestions);
        Assert.Empty(t.Options());
        Assert.Equal("", t.Cut.Find("input").GetAttribute("value"));
        Assert.Equal("false", t.Cut.Find("input").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task Leaving_the_box_closes_the_list_but_keeps_the_text()
    {
        using var t = await Opened();
        await t.Cut.Find("input").BlurAsync(new FocusEventArgs());
        Assert.Empty(t.Options());
        Assert.Empty(t.Cut.FindAll(".member-picker-empty"));
        Assert.Equal("budi", t.Cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public async Task A_search_still_running_when_the_box_is_left_opens_nothing()
    {
        using var t = new Typing();
        t.Handler.HoldFor = "budi";
        t.Type("budi");
        await t.Debounce();
        await t.Cut.Find("input").BlurAsync(new FocusEventArgs());
        await t.Release();
        Assert.Empty(t.Options());
    }

    [Fact]
    public async Task Removing_the_picker_takes_its_open_list_off_the_page()
    {
        using var t = await Opened();
        Assert.Empty(t.PopupsReturned());
        t.Cut.Instance.Dispose();
        Assert.IsType<Microsoft.AspNetCore.Components.ElementReference>(Assert.Single(t.PopupsReturned()));
    }

    [Fact]
    public async Task Moving_the_mouse_over_the_active_name_does_not_render_again()
    {
        using var t = await Opened();
        var before = t.Cut.RenderCount;
        await t.Cut.Find(".member-picker-opt").MouseMoveAsync(new MouseEventArgs());
        await t.Cut.Find(".member-picker-opt").MouseMoveAsync(new MouseEventArgs());
        Assert.Equal(before, t.Cut.RenderCount);
        await t.Enter();
        Assert.Equal("NIK-budi", Assert.Single(t.Picked)!.Nik);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("<p><br></p>", true)]
    [InlineData("<p>&nbsp;</p><div> </div>", true)]
    [InlineData("<p>Hi Budi</p>", false)]
    [InlineData("<p><img src=\"x.png\"></p>", false)]
    public void Composer_treats_only_blank_markup_as_an_empty_body(string? html, bool empty)
        => Assert.Equal(empty, MailComposer.IsBodyEmpty(html));
}
