using Bunit;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPop.Tests;

/// The conflict questions of Files (audit item 62, B-4/B-5): who is asked, what "do the same for the rest" covers,
/// how a folder merge asks about each file, and what the dialog says.
public class FileConflictFlowTests
{
    private static ConflictSideDto File(long size = 100, long mtime = 1000) => new(false, size, mtime, null);
    private static ConflictSideDto Dir(int items = 3, long mtime = 1000) => new(true, 0, mtime, items);
    private static ConflictDto Clash(string path, string dest, ConflictSideDto? incoming = null, ConflictSideDto? existing = null, bool bin = true, bool self = false)
        => new(path, path[(path.LastIndexOf('/') + 1)..], dest, path[(path.LastIndexOf('/') + 1)..], "x (2)", incoming ?? File(), existing ?? File(), bin, self);

    private static FileConflictFlow Flow(Func<IReadOnlyList<string>, string?, List<ConflictDto>> clashes, List<ConflictPrompt> asked,
        Func<ConflictPrompt, ConflictDecision> answer, Func<string, List<SynoItemDto>>? list = null)
        => new((paths, dest, _) => Task.FromResult<List<ConflictDto>?>(clashes(paths, dest)),
               p => Task.FromResult<List<SynoItemDto>?>(list?.Invoke(p) ?? []),
               p => { asked.Add(p); return Task.FromResult(answer(p)); });

    [Fact]
    public async Task Only_items_with_a_taken_name_are_asked_about()
    {
        var asked = new List<ConflictPrompt>();
        var flow = Flow((paths, _) => [Clash("/s/in/b.txt", "/s/out")], asked, _ => new(ConflictChoice.Replace, false));

        var plan = await flow.PlanAsync(ConflictVerb.Move, ["/s/in/a.txt", "/s/in/b.txt"], "/s/out", "out");

        Assert.Single(asked);
        Assert.Equal("b.txt", asked[0].Conflict.Name);
        var b = Assert.Single(plan.Batches);
        Assert.Equal(["/s/in/a.txt", "/s/in/b.txt"], b.Paths);
        Assert.Equal(["/s/in/b.txt"], b.Replace);
        Assert.Empty(b.KeepBoth);
    }

    [Fact]
    public async Task Skip_leaves_the_item_out_and_counts_it()
    {
        var flow = Flow((_, _) => [Clash("/s/in/a.txt", "/s/out")], [], _ => new(ConflictChoice.Skip, false));
        var plan = await flow.PlanAsync(ConflictVerb.Copy, ["/s/in/a.txt", "/s/in/c.txt"], "/s/out", "out");
        Assert.Equal(["/s/in/c.txt"], plan.Batches.Single().Paths);
        Assert.Equal(1, plan.Skipped);
    }

    [Fact]
    public async Task Do_the_same_for_the_rest_asks_once()
    {
        var asked = new List<ConflictPrompt>();
        var flow = Flow((_, _) => [Clash("/s/in/a.txt", "/s/out"), Clash("/s/in/b.txt", "/s/out"), Clash("/s/in/c.txt", "/s/out")],
            asked, _ => new(ConflictChoice.KeepBoth, ApplyToRest: true));

        var plan = await flow.PlanAsync(ConflictVerb.Move, ["/s/in/a.txt", "/s/in/b.txt", "/s/in/c.txt"], "/s/out", "out");

        Assert.Single(asked);
        Assert.Equal(3, asked[0].OfTotal);
        Assert.Equal(["/s/in/a.txt", "/s/in/b.txt", "/s/in/c.txt"], plan.Batches.Single().KeepBoth);
    }

    [Fact]
    public async Task Stop_cancels_everything()
    {
        var flow = Flow((_, _) => [Clash("/s/in/a.txt", "/s/out")], [], _ => new(ConflictChoice.Stop, false));
        var plan = await flow.PlanAsync(ConflictVerb.Move, ["/s/in/a.txt", "/s/in/b.txt"], "/s/out", "out");
        Assert.True(plan.Stopped);
    }

    [Fact]
    public async Task An_item_is_never_replaced_by_itself()
    {
        var flow = Flow((_, _) => [Clash("/s/d/a.txt", "/s/d", self: true)], [], _ => new(ConflictChoice.Replace, false));
        var plan = await flow.PlanAsync(ConflictVerb.Copy, ["/s/d/a.txt"], "/s/d", "d");
        var b = plan.Batches.Single();
        Assert.Empty(b.Replace);
        Assert.Equal(["/s/d/a.txt"], b.KeepBoth);
    }

    [Fact]
    public async Task Replace_on_two_folders_merges_and_asks_about_each_file_inside()
    {
        var asked = new List<ConflictPrompt>();
        // /s/in/E meets /s/out/E; inside, y.txt clashes and x.txt does not.
        var flow = Flow((paths, dest) => dest == "/s/out"
                ? [Clash("/s/in/E", "/s/out", Dir(2), Dir(5))]
                : [Clash("/s/in/E/y.txt", "/s/out/E")],
            asked,
            p => p.Conflict.IsFolderClash() ? new(ConflictChoice.Replace, false) : new(ConflictChoice.Skip, false),
            list: path => [new SynoItemDto("x.txt", "/s/in/E/x.txt", false, 1, 1), new SynoItemDto("y.txt", "/s/in/E/y.txt", false, 1, 1)]);

        var plan = await flow.PlanAsync(ConflictVerb.Move, ["/s/in/E"], "/s/out", "out");

        Assert.Equal(2, asked.Count); // the folder, then the file inside it
        Assert.Equal("E", asked[1].DestLabel);
        Assert.Equal(["/s/in/E"], plan.CleanupEmpty);
        var inner = plan.Batches.Single(b => b.DestDir == "/s/out/E");
        Assert.Equal(["/s/in/E/x.txt"], inner.Paths); // y.txt was skipped
        Assert.Equal(1, plan.Skipped);
        Assert.Empty(plan.Batches.Single(b => b.DestDir == "/s/out").Paths); // the folder itself is not moved as a whole
    }

    [Fact]
    public async Task Upload_modes_follow_each_answer_and_stop_returns_null()
    {
        var found = new List<ConflictDto> { Clash("a.txt", "/s/d"), Clash("b.txt", "/s/d") };
        ConflictPrompt? first = null;
        var modes = await FileConflictFlow.PlanUploadAsync(["a.txt", "b.txt", "c.txt"], [10, 20, 30], [5_000_000, 6_000_000, 7_000_000], "d",
            _ => Task.FromResult<List<ConflictDto>?>(found),
            p => { first ??= p; return Task.FromResult(p.Conflict.Name == "a.txt" ? new ConflictDecision(ConflictChoice.Skip, false) : new ConflictDecision(ConflictChoice.Replace, false)); });

        Assert.Equal(["skip", "replace", "send"], modes);
        Assert.Equal(10, first!.Conflict.Incoming.Size);   // what the browser is about to send
        Assert.Equal(5_000, first.Conflict.Incoming.Mtime); // JS gives milliseconds

        Assert.Null(await FileConflictFlow.PlanUploadAsync(["a.txt"], [1], [1], "d", _ => Task.FromResult<List<ConflictDto>?>(found),
            _ => Task.FromResult(new ConflictDecision(ConflictChoice.Stop, false))));
    }

    [Fact]
    public void Dialog_text_names_the_item_the_folder_and_what_each_button_does()
    {
        var p = new ConflictPrompt(ConflictVerb.Upload, Clash("DRAFT KPI.xlsx", "/sja/KPI/2026", File(2_100_000, 2000), File(2_000_000, 1000)) with { KeepBothName = "DRAFT KPI (2).xlsx" }, 3, 1, 2, "2026");
        Assert.Equal("“DRAFT KPI.xlsx” is already in 2026", ConflictText.Title(p));
        Assert.Equal("Uploading 3 files to 2026 · conflict 1 of 2", ConflictText.Subtitle(p));
        Assert.Equal("Yours is saved as “DRAFT KPI (2).xlsx”.", ConflictText.Keep(p));
        Assert.Contains("Recycle Bin first", ConflictText.Replace(p));
        Assert.Equal((false, true), ConflictText.Newer(p.Conflict));
        Assert.Equal("Stop upload", ConflictText.Stop(p.Verb));

        var noBin = p with { Conflict = p.Conflict with { RecycleBin = false } };
        Assert.Contains("could not be confirmed", ConflictText.Replace(noBin));

        var folder = new ConflictPrompt(ConflictVerb.Move, Clash("/s/in/Evidence Q4", "/s/a", Dir(31), Dir(12)), 4, 1, 1, "Archive 2025");
        Assert.Equal("A folder “Evidence Q4” is already in Archive 2025", ConflictText.Title(folder));
        Assert.Contains("merged", ConflictText.Replace(folder));
        Assert.Equal("12 items", ConflictText.Meta(folder.Conflict.Existing, "modified").Split(" · ")[0]);

        var back = new ConflictPrompt(ConflictVerb.PutBack, Clash("/sja/#recycle/KPI/a.xlsx", "/sja/KPI"), 1, 1, 1, "");
        Assert.Equal("“a.xlsx” is already in its old folder", ConflictText.Title(back));
        Assert.Equal("It stays in the Recycle Bin.", ConflictText.Skip(back));
        Assert.Equal("Cancel", ConflictText.Stop(back.Verb));
    }

    [Fact]
    public async Task Replace_on_a_share_without_a_confirmed_bin_is_sent_with_the_users_explicit_yes_only()
    {
        var asked = new List<ConflictPrompt>();
        var flow = Flow((_, _) => [Clash("/s/in/a.txt", "/s/out", bin: false)], asked, _ => new(ConflictChoice.Replace, false, ConfirmedNoBin: true));
        var plan = await flow.PlanAsync(ConflictVerb.Move, ["/s/in/a.txt"], "/s/out", "out");
        Assert.Equal(["/s/in/a.txt"], plan.Batches.Single().ReplaceWithoutBin);

        // With a confirmed bin no extra yes is needed or sent.
        var withBin = Flow((_, _) => [Clash("/s/in/a.txt", "/s/out", bin: true)], [], _ => new(ConflictChoice.Replace, false));
        Assert.Empty((await withBin.PlanAsync(ConflictVerb.Move, ["/s/in/a.txt"], "/s/out", "out")).Batches.Single().ReplaceWithoutBin);
    }

    [Fact]
    public async Task A_remembered_replace_asks_again_before_it_reaches_a_share_without_a_confirmed_bin()
    {
        var asked = new List<ConflictPrompt>();
        // First conflict has a bin and the user ticks "do the same"; the second share's bin is unconfirmed.
        var flow = Flow((_, _) => [Clash("/s/in/a.txt", "/s/out", bin: true), Clash("/s/in/b.txt", "/s/out", bin: false)], asked,
            p => new(ConflictChoice.Replace, ApplyToRest: p.Conflict.Name == "a.txt"));

        var plan = await flow.PlanAsync(ConflictVerb.Move, ["/s/in/a.txt", "/s/in/b.txt"], "/s/out", "out");

        Assert.Equal(2, asked.Count); // b.txt was not replaced silently on the strength of the first answer
        Assert.Empty(plan.Batches.Single().ReplaceWithoutBin); // and a plain Replace answer carries no confirmation
    }

    [Fact]
    public async Task Replace_is_turned_into_keep_both_when_the_existing_item_contains_the_incoming_one()
    {
        var flow = Flow((_, _) => [Clash("/s/x/b/b", "/s/x") with { InsideExisting = true }], [], _ => new(ConflictChoice.Replace, false));
        var b = (await flow.PlanAsync(ConflictVerb.Move, ["/s/x/b/b"], "/s/x", "x")).Batches.Single();
        Assert.Empty(b.Replace);
        Assert.Equal(["/s/x/b/b"], b.KeepBoth);
    }

    [Fact]
    public async Task Upload_replace_without_a_confirmed_bin_is_sent_as_replace_nobin_only_after_the_yes()
    {
        var found = new List<ConflictDto> { Clash("a.txt", "/s/d", bin: false) };
        var modes = await FileConflictFlow.PlanUploadAsync(["a.txt"], [1], [1], "d", _ => Task.FromResult<List<ConflictDto>?>(found),
            _ => Task.FromResult(new ConflictDecision(ConflictChoice.Replace, false, ConfirmedNoBin: true)));
        Assert.Equal(["replace-nobin"], modes);
    }

    // ── The dialogs as rendered ────────────────────────────────────────────────

    private static BunitContext Ctx()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddScoped<OverlayStack>();
        return ctx;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Conflict_dialog_offers_skip_replace_keep_both_and_reports_the_choice(bool phone)
    {
        using var ctx = Ctx();
        ConflictDecision? got = null;
        var p = new ConflictPrompt(ConflictVerb.Upload, Clash("a.xlsx", "/s/d"), 2, 1, 2, "d");
        var cut = ctx.Render<FileConflictDialog>(x => x.Add(c => c.Prompt, p).Add(c => c.Phone, phone)
            .Add(c => c.OnDecision, EventCallback.Factory.Create<ConflictDecision>(this, d => got = d)));

        var labels = cut.FindAll("button.fx-primary, button.fx-secondary").Select(b => b.TextContent.Trim()).ToList();
        Assert.Contains("Skip", labels);
        Assert.Contains("Replace", labels);
        Assert.Contains("Keep both", labels);
        Assert.Contains("Stop upload", cut.Markup);
        Assert.Contains("Do the same for the other conflict", cut.Markup);

        cut.Find("input[type=checkbox]").Change(true);
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Keep both").Click();
        Assert.Equal(new ConflictDecision(ConflictChoice.KeepBoth, true), got);
    }

    [Fact]
    public void Conflict_dialog_has_no_replace_for_a_copy_into_its_own_folder_and_no_rest_box_for_a_single_conflict()
    {
        using var ctx = Ctx();
        var p = new ConflictPrompt(ConflictVerb.Copy, Clash("/s/d/a.txt", "/s/d", self: true), 1, 1, 1, "d");
        var cut = ctx.Render<FileConflictDialog>(x => x.Add(c => c.Prompt, p));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Replace");
        Assert.Empty(cut.FindAll("input[type=checkbox]"));
    }

    [Fact]
    public void Replace_on_an_unconfirmed_bin_needs_a_second_click_that_says_it_is_for_good()
    {
        using var ctx = Ctx();
        ConflictDecision? got = null;
        var p = new ConflictPrompt(ConflictVerb.Move, Clash("/s/in/a.txt", "/s/out", bin: false), 1, 1, 1, "out");
        var cut = ctx.Render<FileConflictDialog>(x => x.Add(c => c.Prompt, p).Add(c => c.OnDecision, EventCallback.Factory.Create<ConflictDecision>(this, d => got = d)));

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Replace").Click();
        Assert.Null(got); // nothing yet: the user is asked to confirm
        Assert.Contains("can't be kept", cut.Markup);
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Replace for good").Click();
        Assert.Equal(new ConflictDecision(ConflictChoice.Replace, false, true), got);
    }

    [Fact]
    public void Replace_with_a_confirmed_bin_answers_at_once_and_is_hidden_when_it_would_delete_the_item_itself()
    {
        using var ctx = Ctx();
        ConflictDecision? got = null;
        var p = new ConflictPrompt(ConflictVerb.Move, Clash("/s/in/a.txt", "/s/out", bin: true), 1, 1, 1, "out");
        var cut = ctx.Render<FileConflictDialog>(x => x.Add(c => c.Prompt, p).Add(c => c.OnDecision, EventCallback.Factory.Create<ConflictDecision>(this, d => got = d)));
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Replace").Click();
        Assert.Equal(ConflictChoice.Replace, got!.Choice);

        var inside = p with { Conflict = p.Conflict with { InsideExisting = true } };
        var cut2 = ctx.Render<FileConflictDialog>(x => x.Add(c => c.Prompt, inside));
        Assert.DoesNotContain(cut2.FindAll("button"), b => b.TextContent.Trim() == "Replace");
    }

    [Fact]
    public void Closing_the_dialog_stops_the_operation()
    {
        using var ctx = Ctx();
        ConflictDecision? got = null;
        var p = new ConflictPrompt(ConflictVerb.Move, Clash("/s/in/a.txt", "/s/out"), 1, 1, 1, "out");
        var cut = ctx.Render<FileConflictDialog>(x => x.Add(c => c.Prompt, p).Add(c => c.OnDecision, EventCallback.Factory.Create<ConflictDecision>(this, d => got = d)));
        cut.Find("button.modal-x").Click();
        Assert.Equal(ConflictChoice.Stop, got!.Choice);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_bin_dialog_names_the_share_site_and_count(bool phone)
    {
        using var ctx = Ctx();
        var cut = ctx.Render<EmptyBinDialog>(x => x.Add(c => c.Phone, phone).Add(c => c.Open, true).Add(c => c.Share, "sja").Add(c => c.Site, "SPJ").Add(c => c.Count, 24).Add(c => c.Oldest, 1_790_000_000));
        Assert.Contains(phone ? "Empty “sja”?" : "Empty the Recycle Bin of “sja”?", cut.Markup);
        Assert.Contains("24 items", cut.Markup);
        Assert.Contains("Delete 24 items", cut.Markup);
        Assert.Contains("on SPJ", cut.Markup);
        Assert.Contains("other people deleted", cut.Markup);
    }
}

internal static class ConflictDtoTestExtensions
{
    public static bool IsFolderClash(this ConflictDto c) => c.Incoming.IsDir && c.Existing.IsDir;
}
