using Bunit;
using IPop.Application.Files;
using IPop.Web.Components.Files;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Xunit;

namespace IPop.Tests;

/// Item 62, group 6: the Files redesign components (approved mockup BIGIS 62).
public class FilesRedesignTests
{
    private static BunitContext Context()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        return ctx;
    }

    private static FileRow Row(string name, bool dir = false, string site = "spj", string folder = "/sja/KPI") =>
        new(site, new SynoItemDto(name, $"{folder}/{name}", dir, dir ? 0 : 2048, 1_767_000_000, 1_760_000_000, "rina.wulandari"));

    private static List<FileEntry> Entries(params FileRow[] rows) => rows.Select((r, i) => new FileEntry(FileEntryKind.Row, i, r)).ToList();

    // ── U-10 + F-1: a real grid, virtualised ──────────────────────────────────

    [Fact]
    public void List_is_a_grid_of_rows_and_cells_not_a_listbox_with_buttons()
    {
        using var ctx = Context();
        var cut = ctx.Render<FilesList>(p => p.Add(x => x.Entries, Entries(Row("Archive", dir: true), Row("KPI.xlsx")))
            .Add(x => x.Label, "2026").Add(x => x.IsSelected, r => r.Item.Name == "KPI.xlsx"));
        var grid = cut.Find("[role=grid]");
        Assert.Equal("true", grid.GetAttribute("aria-multiselectable"));
        Assert.Empty(cut.FindAll("[role=listbox], [role=option]"));
        var rows = cut.FindAll(".fx-item[role=row]");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.NotEmpty(r.QuerySelectorAll("[role=gridcell]")));
        Assert.Equal("true", rows[1].GetAttribute("aria-selected"));
        Assert.Contains("is-selected", rows[1].ClassName);
        // Icon buttons carry a name (not a title only).
        Assert.All(cut.FindAll("button.fx-more"), b => Assert.StartsWith("Actions for ", b.GetAttribute("aria-label")));
        Assert.Equal("Choose columns", cut.Find(".p62-colbtn").GetAttribute("aria-label"));
    }

    [Fact]
    public void A_5000_row_folder_renders_only_the_rows_on_screen()
    {
        using var ctx = Context();
        var rows = Enumerable.Range(0, 5000).Select(i => Row($"Document {i:00000}.pdf")).ToArray();
        var cut = ctx.Render<FilesList>(p => p.Add(x => x.Entries, Entries(rows)));
        var drawn = cut.FindAll(".fx-item").Count;
        Assert.InRange(drawn, 1, 200);   // Virtualize: a screenful plus overscan, never 5,000
        Assert.Equal("5001", cut.Find("[role=grid]").GetAttribute("aria-rowcount"));
    }

    [Fact]
    public void Optional_columns_owner_and_created_add_cells_and_grow_the_template()
    {
        using var ctx = Context();
        var cols = new FileColumns(Where: false, Kind: true, Owner: true, Created: true);
        var cut = ctx.Render<FilesList>(p => p.Add(x => x.Entries, Entries(Row("KPI.xlsx"))).Add(x => x.Columns, cols));
        Assert.Contains("Owner", cut.Find(".fx-head").TextContent);
        Assert.Contains("Date Created", cut.Find(".fx-head").TextContent);
        Assert.Equal("rina.wulandari", cut.Find(".fx-item .c-owner").TextContent);
        Assert.Contains("var(--w-owner, 140px))", cut.Find(".fx-list").GetAttribute("style"));
        Assert.Equal(7, cols.Count);
        Assert.DoesNotContain("Modified by", cut.Markup);   // DSM cannot prove who modified a file (owner's decision)
    }

    [Fact]
    public void Search_groups_show_site_heading_count_and_show_more()
    {
        using var ctx = Context();
        string? more = null;
        var entries = new List<FileEntry>
        {
            new(FileEntryKind.Group, 0, Site: "spj", Count: 18),
            new(FileEntryKind.Row, 1, Row("KPI.xlsx")),
            new(FileEntryKind.More, 2, Site: "spj", Hidden: 11),
        };
        var cut = ctx.Render<FilesList>(p => p.Add(x => x.Entries, entries).Add(x => x.Highlight, "kpi")
            .Add(x => x.OnShowMore, EventCallback.Factory.Create<string>(this, s => more = s)));
        Assert.Contains("18 results", cut.Find(".p62-group").TextContent);
        Assert.Equal("KPI", cut.Find(".fx-name mark").TextContent);
        cut.Find(".p62-group.more button").Click();
        Assert.Equal("spj", more);
        Assert.Contains("Show 11 more from SPJ", cut.Markup);
    }

    // ── U-2: one breadcrumb, middle folded ────────────────────────────────────

    [Fact]
    public void Breadcrumb_folds_the_middle_into_a_menu_and_every_crumb_is_a_drop_target()
    {
        using var ctx = Context();
        (IReadOnlyList<(string Name, string Path)> Hidden, MouseEventArgs Args)? menu = null;
        string? went = null;
        var folders = new List<(string, string)> { ("sja", "/sja"), ("SJA SPJ", "/sja/SJA SPJ"), ("KPI ICT", "/sja/SJA SPJ/KPI ICT"), ("2026", "/sja/SJA SPJ/KPI ICT/2026"), ("Evidence Q4", "/sja/SJA SPJ/KPI ICT/2026/Evidence Q4"), ("Uptime", "/sja/SJA SPJ/KPI ICT/2026/Evidence Q4/Uptime") };
        var cut = ctx.Render<FilesBreadcrumb>(p => p.Add(x => x.RootLabel, "SPJ").Add(x => x.Folders, folders).Add(x => x.DropServer, "spj")
            .Add(x => x.OnNavigate, EventCallback.Factory.Create<string>(this, v => went = v))
            .Add(x => x.OnMore, EventCallback.Factory.Create<(IReadOnlyList<(string Name, string Path)>, MouseEventArgs)>(this, v => menu = v)));
        Assert.Equal("Uptime", cut.Find("h1[aria-current=page]").TextContent.Trim());
        var crumbs = cut.FindAll("button.p62-crumb:not(.more)");
        Assert.Equal(["SPJ", "Evidence Q4"], crumbs.Select(c => c.TextContent.Trim()));
        Assert.All(crumbs, c => Assert.Equal("spj", c.GetAttribute("data-drop-server")));
        cut.Find(".p62-crumb.more").Click();
        Assert.Equal(["sja", "SJA SPJ", "KPI ICT", "2026"], menu!.Value.Hidden.Select(h => h.Name));
        cut.FindAll("button.p62-crumb:not(.more)")[1].Click();
        Assert.Equal("/sja/SJA SPJ/KPI ICT/2026/Evidence Q4", went);
    }

    [Fact]
    public void Breadcrumb_in_the_recycle_bin_takes_no_drops()
    {
        using var ctx = Context();
        var cut = ctx.Render<FilesBreadcrumb>(p => p.Add(x => x.RootLabel, "Recycle Bin · SPJ").Add(x => x.RootIcon, "trash-2")
            .Add(x => x.Folders, new List<(string, string)> { ("sja", "/sja") }));
        Assert.Null(cut.Find("button.p62-crumb").GetAttribute("data-drop-server"));
    }

    // ── U-1: dot + icon, popover with reason, time and the fix ────────────────

    private static SideSite Site(string id, string key, bool open = false, IReadOnlyList<string>? shares = null) =>
        new(id, id.ToUpperInvariant(), "127.0.0.1", NasSiteView.For(key, id.ToUpperInvariant(), "dimas",
            key == "timeout" ? new SiteStatusDto(id, SiteStates.Slow, "dimas", "No reply", new DateTime(2026, 12, 16, 3, 42, 0, DateTimeKind.Utc), "timeout") : null),
            open, false, false, shares, null);

    [Fact]
    public void Sidebar_shows_a_small_status_dot_with_an_icon_never_the_big_red_box()
    {
        using var ctx = Context();
        string? status = null;
        var cut = ctx.Render<FilesSidebar>(p => p.Add(x => x.Sites, [Site("spj", "ok", open: true, shares: ["/sja", "/home"]), Site("krw", "timeout", open: true), Site("jtb", "wrong")])
            .Add(x => x.OnStatus, EventCallback.Factory.Create<string>(this, s => status = s)));
        Assert.Empty(cut.FindAll(".nas-side-state"));
        var krw = cut.Find("[data-stat=krw]");
        Assert.Contains("st-err", krw.ClassName);
        Assert.Equal("KRW: Not answering", krw.GetAttribute("aria-label"));
        Assert.Equal("Not answering", krw.GetAttribute("data-tip"));
        Assert.NotNull(krw.QuerySelector("i[data-lucide=wifi-off]"));          // icon + colour
        Assert.NotNull(cut.Find("[data-stat=jtb] i[data-lucide=key-round]"));
        Assert.Equal("SPJ: Signed in", cut.Find(".fx-dot.on").GetAttribute("aria-label"));
        Assert.Equal(2, cut.FindAll(".fx-share").Count);                       // a down site never lists shares
        krw.Click();
        Assert.Equal("krw", status);
    }

    [Fact]
    public void Status_popover_names_the_reason_check_time_and_the_fix()
    {
        using var ctx = Context();
        var acts = new List<string>();
        var view = NasSiteView.For("timeout", "KRW", "dimas", new SiteStatusDto("krw", SiteStates.Slow, "dimas", "No reply", new DateTime(2026, 12, 16, 3, 42, 0, DateTimeKind.Utc), "timeout"));
        var cut = ctx.Render<SiteStatusPopover>(p => p.Add(x => x.View, view).Add(x => x.Site, "KRW")
            .Add(x => x.OnAction, EventCallback.Factory.Create<string>(this, a => acts.Add(a))));
        Assert.Equal("KRW status", cut.Find("[role=dialog]").GetAttribute("aria-label"));
        Assert.Contains("Not answering", cut.Markup);
        Assert.Contains(view.Why, cut.Markup);
        Assert.Contains("Checked " + new DateTime(2026, 12, 16, 3, 42, 0, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm"), cut.Markup);
        cut.Find("button.fx-primary").Click();
        cut.Find("button.fx-secondary").Click();
        Assert.Equal(["retry", "open"], acts);
        Assert.Contains("Try again", cut.Find("button.fx-primary").TextContent);
        Assert.Contains("Open KRW", cut.Find("button.fx-secondary").TextContent);
    }

    // ── U-6: scope label, counts per site, sites not searched ─────────────────

    [Fact]
    public void Search_scope_reads_folder_site_all_and_names_sites_not_searched()
    {
        using var ctx = Context();
        var down = NasSiteView.For("timeout", "KRW", null);
        var ok = NasSiteView.For("ok", "SPJ", "dimas");
        var cut = ctx.Render<FilesSearchScope>(p => p.Add(x => x.FolderLabel, "In ‘2026’").Add(x => x.SiteLabel, "SPJ").Add(x => x.Scope, "all")
            .Add(x => x.Tallies, [new SearchTally("spj", "SPJ", 18, true, false, ok), new SearchTally("krw", "KRW", 0, false, false, down)]));
        Assert.Equal(["In ‘2026’", "SPJ", "All sites"], cut.FindAll("[role=radio]").Select(b => b.TextContent.Trim()));
        Assert.Equal("true", cut.Find("[role=radio].on").GetAttribute("aria-checked"));
        Assert.Contains("All sites", cut.Find("[role=radio].on").TextContent);
        Assert.Contains("18", cut.Find(".p62-tally:not(.down)").TextContent);
        var no = cut.Find(".p62-tally.down");
        Assert.Contains("KRW not searched", no.TextContent);
        Assert.NotNull(no.QuerySelector("i[data-lucide=wifi-off]"));
    }

    // ── U-4: preview pane ─────────────────────────────────────────────────────

    [Fact]
    public void Preview_pane_shows_metadata_and_quick_look_and_full_view_for_office()
    {
        using var ctx = Context();
        var acts = new List<string>();
        var r = Row("DRAFT KPI 2026.xlsx");
        var cut = ctx.Render<FilesPreviewPane>(p => p.Add(x => x.Row, r).Add(x => x.Previewable, true).Add(x => x.FullView, true).Add(x => x.CoAuthor, true)
            .Add(x => x.CanAct, _ => true).Add(x => x.WhereText, _ => "sja › KPI")
            .Add(x => x.OnAction, EventCallback.Factory.Create<string>(this, a => acts.Add(a))));
        Assert.Contains("DRAFT KPI 2026.xlsx", cut.Find("h3").TextContent);
        Assert.Contains("sja › KPI", cut.Find("dl").TextContent);
        Assert.Contains("rina.wulandari", cut.Find("dl").TextContent);
        Assert.Contains("Created", cut.Find("dl").TextContent);
        cut.Find("button:contains('Quick Look')").Click();
        cut.Find("button:contains('Open full view')").Click();
        cut.Find("button[aria-label='Open to edit']").Click();
        Assert.Equal(["quicklook", "fullview", "edit"], acts);
        Assert.All(cut.FindAll(".p62-pv-icons button"), b => Assert.False(string.IsNullOrEmpty(b.GetAttribute("aria-label"))));
    }

    [Fact]
    public void Preview_pane_sums_up_a_multi_selection()
    {
        using var ctx = Context();
        var cut = ctx.Render<FilesPreviewPane>(p => p.Add(x => x.Selected, [Row("a.pdf"), Row("b.pdf"), Row("c.xlsx")]).Add(x => x.CanAct, _ => true));
        Assert.Contains("3 items", cut.Find("h3").TextContent);
        Assert.Contains("Download zip", cut.Markup);
        Assert.Contains("2 PDF documents", cut.Find("dl").TextContent);
    }

    // ── Quick Look header ─────────────────────────────────────────────────────

    [Fact]
    public void Quick_look_says_view_only_with_full_view_next_to_open_to_edit()
    {
        using var ctx = Context();
        var cut = ctx.Render<FilesQuickLook>(p => p.Add(x => x.Item, new SynoItemDto("KPI.xlsx", "/sja/KPI.xlsx", false, 2048, 1_767_000_000))
            .Add(x => x.FullViewUrl, "/files/editor?server=spj&path=%2Fsja%2FKPI.xlsx&mode=view").Add(x => x.EditUrl, "/files/editor?server=spj&path=%2Fsja%2FKPI.xlsx"));
        var acts = cut.Find(".fx-ql-acts");
        Assert.Contains("View only", acts.TextContent);
        var links = acts.QuerySelectorAll("a.fx-ql-open").Select(a => a.TextContent.Trim()).ToList();
        Assert.Equal(["Open full view", "Open to edit"], links);
        Assert.EndsWith("&mode=view", acts.QuerySelector("a.p62-full")!.GetAttribute("href"));
        Assert.All(acts.QuerySelectorAll("button.fx-tb"), b => Assert.False(string.IsNullOrEmpty(b.GetAttribute("aria-label"))));
    }

    // ── U-3 / U-9 ─────────────────────────────────────────────────────────────

    [Fact]
    public void Empty_folder_offers_upload_and_new_folder()
    {
        using var ctx = Context();
        int up = 0, nf = 0;
        var cut = ctx.Render<FilesEmpty>(p => p.Add(x => x.Folder, "Evidence Q4").Add(x => x.CanAdd, true)
            .Add(x => x.OnUpload, EventCallback.Factory.Create(this, () => up++)).Add(x => x.OnNewFolder, EventCallback.Factory.Create(this, () => nf++)));
        Assert.Contains("This folder is empty", cut.Markup);
        cut.Find("button.fx-primary").Click();
        cut.Find("button.fx-secondary").Click();
        Assert.Equal((1, 1), (up, nf));
    }

    [Fact]
    public void Skeleton_keeps_the_lists_shape_and_a_stale_listing_is_inert()
    {
        using var ctx = Context();
        var sk = ctx.Render<FilesSkeleton>(p => p.Add(x => x.Columns, new FileColumns(false, true, true, false)));
        Assert.Equal("true", sk.Find(".p62-skel").GetAttribute("aria-busy"));
        Assert.Contains("Owner", sk.Find(".fx-head").TextContent);
        var list = ctx.Render<FilesList>(p => p.Add(x => x.Entries, Entries(Row("Old", dir: true))).Add(x => x.Stale, true).Add(x => x.Site, "spj").Add(x => x.CanAct, _ => true));
        Assert.Contains("is-stale", list.Find(".fx-list").ClassName);
        Assert.Equal("false", list.Find(".fx-item").GetAttribute("draggable"));
        Assert.Null(list.Find(".fx-item").GetAttribute("data-drop-path"));
    }

    // ── DSM owner + created time reach the listing ────────────────────────────

    [Fact]
    public void Dsm_list_asks_for_owner_and_time()
    {
        var f = typeof(IPop.Infrastructure.Files.HttpSynologyGateway).GetField("ListAdditional", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var v = (string)f.GetValue(null)!;
        Assert.Contains("\"owner\"", v);
        Assert.Contains("\"time\"", v);
        Assert.DoesNotContain("real_path", v);
    }

    // ── PR #39 review fixes ───────────────────────────────────────────────────

    [Fact]
    public void Pane_thumbnails_use_a_thumb_ticket_for_pictures_pdf_and_workbooks_only()
    {
        Assert.Equal("application/pdf", IPop.Api.Endpoints.FileTicketEndpoints.ThumbMime("a.pdf"));
        Assert.Equal("image/png", IPop.Api.Endpoints.FileTicketEndpoints.ThumbMime("a.PNG"));
        Assert.Equal("application/octet-stream", IPop.Api.Endpoints.FileTicketEndpoints.ThumbMime("KPI.xlsx"));
        Assert.Null(IPop.Api.Endpoints.FileTicketEndpoints.ThumbMime("a.docx"));   // Office pages need a conversion: only on request
        Assert.Null(IPop.Api.Endpoints.FileTicketEndpoints.ThumbMime("a.html"));
        Assert.Equal("thumb", FileLinks.Thumb);
        // A thumb ticket must survive its own round trip (the live check caught a 401 here).
        var dp = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        var grant = new IPop.Api.Endpoints.FileTicketEndpoints.Grant('t', Guid.NewGuid(), "spj", "/s/KPI.xlsx", 9103, 1_767_000_000);
        Assert.Equal(grant, IPop.Api.Endpoints.FileTicketEndpoints.Unprotect(dp, IPop.Api.Endpoints.FileTicketEndpoints.Protect(dp, grant)));
    }

    [Fact]
    public void Selecting_a_workbook_offers_its_first_sheet_instead_of_fetching_it()
    {
        using var ctx = Context();
        var asked = 0;
        var cut = ctx.Render<FilesPreviewPane>(p => p.Add(x => x.Row, Row("KPI.xlsx")).Add(x => x.Offer, "sheet").Add(x => x.Previewable, true)
            .Add(x => x.OnShowPage, EventCallback.Factory.Create(this, () => asked++)));
        Assert.Empty(cut.FindAll(".p62-sheet-thumb"));
        cut.Find("button.p62-showpage").Click();
        Assert.Equal(1, asked);
        Assert.Contains("Show first sheet", cut.Markup);
    }

    [Fact]
    public void Column_header_has_no_empty_icon_placeholder_for_unsorted_columns()
    {
        using var ctx = Context();
        var cut = ctx.Render<FilesList>(p => p.Add(x => x.Entries, Entries(Row("a.pdf"))).Add(x => x.SortKey, "name"));
        Assert.Single(cut.FindAll(".fx-head [role=columnheader] > button:not(.p62-colbtn) i[data-lucide]"));   // only Name (sorted) carries a chevron
        Assert.Empty(cut.FindAll(".fx-head i[data-lucide='']"));
    }
}
