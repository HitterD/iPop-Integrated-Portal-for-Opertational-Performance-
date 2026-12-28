using System.Net;
using System.Net.Http.Json;
using Bunit;
using IPop.Application.Mail;
using IPop.Application.Search;
using IPop.Web.Components;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Web.Components.CommandPalette;

namespace IPop.Tests;

/// Ctrl+K v2 (item 205) in bUnit: the start screen (Quick actions, Frequently contacted, recent searches), chips only for modules
/// with results, Tab moving between chips, the preview of the active row (person facts, admin-only block, mail detail fetched once
/// for the settled row), skeleton rows while a module is still searching, and the no-results screen.
public class GlobalSearchPaletteTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly Guid MailId = Guid.NewGuid();

    private sealed class Api(bool admin = false) : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Calls = new();
        public TaskCompletionSource FilesGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            Calls.Enqueue(path + r.RequestUri.Query);
            var q = System.Web.HttpUtility.ParseQueryString(r.RequestUri.Query)["q"] ?? "";
            var none = q == "zzz";
            if (path == "/api/search/modules/files") await FilesGate.Task.WaitAsync(ct);
            object payload = path switch
            {
                "/api/search/modules" => new[]
                {
                    new SearchModuleInfoDto("directory", "People", "user", 10), new SearchModuleInfoDto("notes", "Notes", "notebook-pen", 20),
                    new SearchModuleInfoDto("mail", "Mail", "mail", 30), new SearchModuleInfoDto("files", "Files", "folder", 40),
                },
                "/api/search/history" => Enumerable.Range(0, 7).Select(i => new SearchHistoryItemDto(Guid.NewGuid(), $"query {i}", DateTime.UtcNow.AddMinutes(-i))).ToArray(),
                "/api/search/frequent-contacts" => new[] { new FrequentContactDto(Guid.NewGuid(), "Hendra Wijaya", "HW", "#2e7d5b", null, "on", Guid.NewGuid().ToString()) },
                "/api/search/modules/directory" => Page("directory", none ? [] : [Person(admin)]),
                "/api/search/modules/notes" => Page("notes", none ? [] : [new("n1", "notes", "Budget Q1 draft", "Note", "the budget stays", "/notes/n1", "notebook-pen", DateTime.UtcNow, "title")]),
                "/api/search/modules/mail" => Page("mail", none ? [] : [new(MailId.ToString(), "mail", "Budget 2027 final", "From Hendra · 16 Dec", null, $"/mail?mailId={MailId}", "mail", DateTime.UtcNow, "title")]),
                "/api/search/modules/files" => Page("files", []),
                _ when path == $"/api/mail/{MailId}" => new MailDetailDto(MailId, Guid.NewGuid(), "Hendra Wijaya", "X", "Budget 2027 final", "Please find the final budget attached.", false, null,
                    DateTime.UtcNow, null, null, 1, false, true, "inbox", null, null, [], [new AttachmentDto(Guid.NewGuid(), "Budget_2027.xlsx", 86000, "application/xlsx", null)], []),
                _ => Array.Empty<object>(),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload, payload.GetType()) };
        }

        private static SearchPageDto Page(string module, List<SearchHitDto> items) => new(module, "ready", items, items.Count, 1, 20, false);

        private static SearchHitDto Person(bool admin) => new(Guid.NewGuid().ToString(), "directory", "Ratna Wulandari", "ICT · IT Infrastructure", null, "/directory/person/x", "user",
            DateTime.UtcNow, "title", AvatarColor: "#4f6d8f", Initials: "RW", Nik: admin ? "19-0087" : Guid.NewGuid().ToString(), Status: "free",
            Person: new SearchPerson("ratna@ipop.co.id", "ICT", "IT Infrastructure", null, "on", admin ? "Asst. Manager 1" : null, admin ? "19-0087" : null));
    }

    private static (BunitContext Ctx, CommandPaletteState Palette) Context(Api api)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AuthState(new HttpClient(api) { BaseAddress = new("http://localhost/") }, ctx.JSInterop.JSRuntime));
        var ph = new PhoneState(ctx.JSInterop.JSRuntime); ph.OnPhoneChanged(false); ctx.Services.AddSingleton(ph);
        var palette = new CommandPaletteState(); ctx.Services.AddSingleton(palette);
        ctx.Services.AddSingleton(new PeopleLinks()); ctx.Services.AddSingleton(new OverlayStack());
        return (ctx, palette);
    }

    private static async Task<IRenderedComponent<CommandPalette>> OpenAsync(BunitContext ctx, CommandPaletteState palette, string? type = null, Api? api = null)
    {
        var cut = ctx.Render<CommandPalette>();
        await cut.InvokeAsync(palette.Open);
        cut.WaitForElement("input[aria-label='Search']");
        if (type is not null) cut.Find("input[aria-label='Search']").Input(type);
        return cut;
    }

    [Fact]
    public async Task Before_typing_shows_recent_searches_Frequently_contacted_and_Quick_actions_for_the_users_modules()
    {
        var api = new Api(); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette);
        cut.WaitForAssertion(() => Assert.Equal(5, cut.FindAll(".gs-hist").Count), Wait);   // at most 5 of the 7
        cut.WaitForAssertion(() => Assert.Equal("Hendra", cut.Find(".gs-ppl .gs-ppl-n").TextContent), Wait);
        var actions = cut.FindAll(".gs-qa-row").Select(b => b.TextContent.Trim()).ToList();
        Assert.Equal(["New mail", "New note"], actions);   // only modules this user may search (mail, notes here)
        Assert.Empty(cut.FindAll(".cp-hint"));               // no ESC pill
        Assert.DoesNotContain("Filter", cut.Find(".gs-foot").TextContent);
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Contains("active", cut.FindAll(".gs-hist")[0].ClassName);
    }

    [Fact]
    public async Task Typing_shows_chips_only_for_modules_with_results_and_Tab_moves_between_them()
    {
        var api = new Api(); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette, "budget");
        cut.WaitForAssertion(() => Assert.Equal(["All", "People", "Notes", "Mail"], Chips(cut)), Wait);   // Files found nothing: no chip
        Assert.Contains("Filter", cut.Find(".gs-foot").TextContent);
        var input = cut.Find(".cp-card input");
        Assert.Equal("1", input.GetAttribute("data-tab-trap"));
        input.KeyDown(new KeyboardEventArgs { Key = "Tab" });
        cut.WaitForAssertion(() => Assert.Equal("People", OnChip(cut)), Wait);
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "Tab" });
        cut.WaitForAssertion(() => Assert.Equal("Notes", OnChip(cut)), Wait);
        // Other modules keep their chip (and count) under a filter, so Tab can keep going.
        Assert.Equal(["All", "People", "Notes", "Mail"], Chips(cut));
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "Tab", ShiftKey = true });
        cut.WaitForAssertion(() => Assert.Equal("People", OnChip(cut)), Wait);
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "Tab", ShiftKey = true });
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "Tab", ShiftKey = true });
        cut.WaitForAssertion(() => Assert.Equal("Mail", OnChip(cut)), Wait);   // wraps around past All
    }

    [Fact]
    public async Task The_preview_shows_the_active_person_without_admin_facts_for_an_ordinary_user()
    {
        var api = new Api(); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette, "ratna");
        cut.WaitForAssertion(() => Assert.Contains("ratna@ipop.co.id", cut.Find(".gs-pv-p").TextContent), Wait);
        cut.WaitForAssertion(() => Assert.Contains("Free now", cut.Find(".gs-pv-p").TextContent), Wait);
        var pv = cut.Find(".gs-pv-p");
        Assert.Equal(["Chat", "Call", "Calendar", "Invite"], pv.QuerySelectorAll(".gs-btn").Select(b => b.TextContent.Trim()));
        Assert.Empty(cut.FindAll(".gs-adm"));
        Assert.Empty(cut.FindAll(".gs-nik"));
        Assert.Empty(cut.FindAll(".cp-cal"));   // Calendar/Invite left the row for the preview
    }

    /// The preview's Call goes through CallState.CreateAsync, the one 1:1 entry the Chat header, Directory, ContactCard and Calls use,
    /// so the microphone is checked (ipopAudio.prepareMic) before anyone is rung. Here the check answers "blocked": nobody is called.
    [Fact]
    public async Task Call_from_the_preview_takes_the_usual_StartCall_path_with_the_microphone_check_first()
    {
        var api = new Api(); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var http = new HttpClient(api) { BaseAddress = new("http://localhost/") };
        var calls = new CallState(new AuthState(http, ctx.JSInterop.JSRuntime), http, ctx.JSInterop.JSRuntime);   // no real call: the mic check below says "blocked"
        ctx.Services.AddSingleton(calls);
        ctx.JSInterop.Setup<MicCheck>("ipopAudio.prepareMic", _ => true).SetResult(new MicCheck(false, "denied", "Microphone blocked"));
        var cut = await OpenAsync(ctx, palette, "ratna");
        cut.WaitForAssertion(() => Assert.Contains("Call", cut.Find(".gs-pv-p").TextContent), Wait);

        await cut.Find(".gs-pv-p .gs-btn:nth-child(2)").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "ipopAudio.prepareMic"), Wait);
        Assert.False(palette.IsOpen);                                   // the palette closed before the call started
        Assert.Equal("Microphone blocked", calls.LastError);            // CreateAsync's own pre-call check answered
        Assert.Contains("/api/calls/config", api.Calls);                // CreateAsync's config refresh ran first
        Assert.DoesNotContain("/api/calls", api.Calls);                 // and nobody was rung (no POST /api/calls)
    }

    [Fact]
    public async Task An_admin_sees_the_NIK_in_the_row_and_an_Admin_only_block_with_position_and_NIK()
    {
        var api = new Api(admin: true); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette, "ratna");
        cut.WaitForAssertion(() => Assert.Equal("19-0087", cut.Find(".ppl .cp-row .gs-nik").TextContent), Wait);
        Assert.StartsWith("Asst. Manager 1 · ICT · IT Infrastructure", cut.Find(".ppl .cp-row .s").TextContent.Trim());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gs-adm")), Wait);   // the preview follows right after the list render
        var adm = cut.Find(".gs-adm");
        Assert.Contains("Admin only", adm.TextContent);
        Assert.Contains("Asst. Manager 1", adm.TextContent);
        Assert.Contains("19-0087", adm.TextContent);
    }

    [Fact]
    public async Task Mail_detail_is_fetched_once_for_the_row_that_stays_active()
    {
        var api = new Api(); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette, "budget");
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".cp-results .cp-row").Count), Wait);
        Assert.DoesNotContain(api.Calls, c => c.StartsWith("/api/mail/"));   // the person row is active: nothing fetched
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });
        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });   // notes, then mail
        cut.WaitForAssertion(() => Assert.Contains("Please find the final", cut.Find(".gs-pv .gs-pv-body").TextContent), Wait);
        Assert.Contains("Budget_2027.xlsx", cut.Find(".gs-pv-att").TextContent);
        Assert.Single(api.Calls, c => c == $"/api/mail/{MailId}");
    }

    [Fact]
    public async Task A_module_still_searching_shows_two_skeleton_rows_and_a_dotted_chip()
    {
        var api = new Api();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette, "budget");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".cp-row")), Wait);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gs-skrow").Count), Wait);
        Assert.NotNull(cut.FindAll(".cp-chip").Single(c => c.TextContent.Contains("Files")).QuerySelector(".cp-chip-dot"));
        api.FilesGate.SetResult();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gs-skrow")), Wait);
        cut.WaitForAssertion(() => Assert.DoesNotContain("Files", Chips(cut)), Wait);
    }

    [Fact]
    public async Task No_results_hides_the_chips_and_offers_three_recent_searches_and_Quick_actions()
    {
        var api = new Api(); api.FilesGate.SetResult();
        var (ctx, palette) = Context(api);
        using var _ = ctx;
        var cut = await OpenAsync(ctx, palette, "zzz");
        cut.WaitForAssertion(() => Assert.Contains("No results for \"zzz\"", cut.Find(".gs-none").TextContent), Wait);
        Assert.Empty(cut.FindAll(".cp-chips"));
        Assert.Equal(3, cut.FindAll(".gs-hist").Count);
        Assert.NotEmpty(cut.FindAll(".gs-qa-row"));
        Assert.Empty(cut.FindAll(".gs-ppl"));
    }

    /// Item 734: a layer registered while the palette was closed swallowed the first Escape after load, everywhere in the app.
    [Fact]
    public async Task Only_an_open_palette_takes_an_Escape_layer_and_closing_it_releases_the_layer()
    {
        var (ctx, palette) = Context(new Api());
        using var _ = ctx;
        var overlays = ctx.Services.GetRequiredService<OverlayStack>();
        var cut = ctx.Render<CommandPalette>();
        Assert.Empty(overlays.Stack);

        for (var visit = 0; visit < 2; visit++)
        {
            await cut.InvokeAsync(palette.Open);
            Assert.Single(overlays.Stack);
            await cut.InvokeAsync(palette.Close);   // backdrop, Enter on a result, Ctrl+K again
            Assert.Empty(overlays.Stack);
        }
    }

    /// Escape reaches both the search box and the page's key listener (ipop.shortcuts → OnEscape → CloseTopAsync), in either
    /// order. Over a dialog, one press must close the palette only.
    [Fact]
    public async Task One_Escape_over_a_dialog_closes_the_palette_only()
    {
        var (ctx, palette) = Context(new Api());
        using var _ = ctx;
        var overlays = ctx.Services.GetRequiredService<OverlayStack>();
        var cut = ctx.Render<CommandPalette>();   // rendered at app load, before any dialog opens
        var dialogOpen = true;
        using var dialog = overlays.Push(() => { dialogOpen = false; return Task.CompletedTask; });
        await cut.InvokeAsync(palette.Open);
        cut.WaitForElement(".cp-card input");

        cut.Find(".cp-card input").KeyDown(new KeyboardEventArgs { Key = "Escape" });   // the box first, as on a later visit
        await cut.InvokeAsync(overlays.CloseTopAsync);

        Assert.False(palette.IsOpen);
        Assert.True(dialogOpen);
        await cut.InvokeAsync(overlays.CloseTopAsync);
        Assert.False(dialogOpen);
    }

    private static List<string> Chips(IRenderedComponent<CommandPalette> cut) =>
        cut.FindAll(".cp-chip").Select(c => c.ChildNodes.First().TextContent.Trim()).ToList();

    private static string OnChip(IRenderedComponent<CommandPalette> cut) => cut.Find(".cp-chip.on").ChildNodes.First().TextContent.Trim();
}
