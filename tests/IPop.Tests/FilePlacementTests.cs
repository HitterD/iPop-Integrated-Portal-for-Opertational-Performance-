using System.IO.Compression;
using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Xunit;

namespace IPop.Tests;

/// Audit item 62, B-4/B-5: nothing is overwritten silently, "Replace" goes through the Recycle Bin,
/// "Put back" returns to the original folder.
public class FilePlacementTests
{
    private static PlaceSpec Move(string[] paths, string dest, string[]? replace = null, string[]? keep = null, string[]? cleanup = null)
        => new(paths, dest, Move: true, Restore: false, replace ?? [], keep ?? [], cleanup ?? []);
    private static PlaceSpec Copy(string[] paths, string dest, string[]? replace = null, string[]? keep = null)
        => new(paths, dest, Move: false, Restore: false, replace ?? [], keep ?? [], []);
    private static PlaceSpec Restore(string[] paths, string[]? replace = null, string[]? keep = null)
        => new(paths, null, Move: true, Restore: true, replace ?? [], keep ?? [], []);

    [Theory]
    [InlineData("Report.xlsx", "Report (2).xlsx")]
    [InlineData("Report", "Report (2)")]
    [InlineData("a.tar.gz", "a (2).tar.gz")]
    [InlineData(".gitignore", ".gitignore (2)")]
    public void UniqueName_adds_the_next_number_before_the_extension(string name, string expected)
        => Assert.Equal(expected, FilePaths.UniqueName(name, [name], isDir: false));

    [Fact]
    public void UniqueName_continues_after_taken_numbers_and_ignores_case()
    {
        Assert.Equal("report (4).xlsx", FilePaths.UniqueName("report.xlsx", ["Report.xlsx", "Report (2).xlsx", "report (3).XLSX"], false));
        Assert.Equal("Report (3).xlsx", FilePaths.UniqueName("Report (2).xlsx", ["Report (2).xlsx"], false));
        Assert.Equal("Evidence Q4 (2)", FilePaths.UniqueName("Evidence Q4", ["Evidence Q4"], isDir: true));
        Assert.Equal("v1.2 (2)", FilePaths.UniqueName("v1.2", ["v1.2"], isDir: true)); // a folder has no extension
    }

    [Theory]
    [InlineData("/sja/#recycle/KPI/2026/a.xlsx", "/sja/KPI/2026")]
    [InlineData("/sja/#recycle/a.xlsx", "/sja")]
    [InlineData("/sja/#recycle/Old scans", "/sja")]
    [InlineData("/sja/KPI/a.xlsx", null)]
    [InlineData("/sja/#recycle", null)]
    [InlineData("/sja/#recycle/../x", null)]
    public void RestoreDir_mirrors_the_original_path(string path, string? expected)
        => Assert.Equal(expected, FilePaths.RestoreDir(path));

    [Fact]
    public async Task A_taken_name_stops_the_move_before_anything_changes()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/in/a.txt", "mine").File("/sja/out/a.txt", "theirs").File("/sja/in/b.txt", "b");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FileConflictException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt", "/sja/in/b.txt"], "/sja/out"), default));

        Assert.Equal(["a.txt"], ex.Names);
        Assert.True(nas.Exists("/sja/in/b.txt")); // b.txt was not moved either: all or nothing
        Assert.Equal("theirs", nas.Text("/sja/out/a.txt"));
        Assert.DoesNotContain(nas.Calls, c => c.StartsWith("move") || c.StartsWith("copy"));
    }

    [Fact]
    public async Task Without_a_clash_move_never_asks_dsm_to_overwrite()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/a.txt", "mine").Dir("/sja/out");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out"), default);

        Assert.Equal(1, r.Placed);
        Assert.Equal("mine", nas.Text("/sja/out/a.txt"));
        Assert.False(nas.Exists("/sja/in/a.txt"));
        Assert.All(nas.Calls.Where(c => c.StartsWith("move")), c => Assert.EndsWith("overwrite=False", c));
    }

    [Fact]
    public async Task Keep_both_stores_name_2_and_leaves_the_existing_file_alone()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/in/a.txt", "mine").File("/sja/out/a.txt", "theirs");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out", keep: ["/sja/in/a.txt"]), default);

        Assert.Equal(1, r.KeptBoth);
        Assert.Equal("theirs", nas.Text("/sja/out/a.txt"));
        Assert.Equal("mine", nas.Text("/sja/out/a (2).txt"));
        Assert.False(nas.Exists("/sja/in/a.txt"));
        Assert.DoesNotContain(nas.Under("/sja/out"), p => p.Contains(".ipop-keep")); // the scratch folder is gone
    }

    [Fact]
    public async Task Replace_moves_the_old_file_to_the_Recycle_Bin_first()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/in/a.txt", "new").File("/sja/out/a.txt", "old");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out", replace: ["/sja/in/a.txt"]), default);

        Assert.True(r.UsedRecycleBin);
        Assert.Equal("new", nas.Text("/sja/out/a.txt"));
        Assert.Equal("old", nas.Text("/sja/#recycle/out/a.txt")); // can be put back
    }

    private static IEnumerable<string> RealDeletes(FakeNas nas) => nas.Calls.Where(c => c.StartsWith("delete") && !c.Contains(".ipop-bin-probe") && !c.Contains(".ipop-keep"));

    [Fact]
    public async Task Replace_on_a_share_whose_bin_cannot_be_confirmed_is_refused_without_a_yes()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/a.txt", "new").File("/sja/out/a.txt", "old");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out", replace: ["/sja/in/a.txt"]), default));

        Assert.Equal("no_recycle_bin", ex.Code);
        Assert.Equal(409, ex.Status);
        Assert.Equal("old", nas.Text("/sja/out/a.txt"));
        Assert.Equal("new", nas.Text("/sja/in/a.txt"));  // nothing was touched
        Assert.Empty(RealDeletes(nas));
    }

    [Fact]
    public async Task Replace_with_the_users_yes_on_a_share_without_a_bin_is_a_plain_overwrite()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/a.txt", "new").File("/sja/out/a.txt", "old");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.PlaceAsync(user, "spj", new PlaceSpec(["/sja/in/a.txt"], "/sja/out", true, false, ["/sja/in/a.txt"], [], [], ["/sja/in/a.txt"]), default);

        Assert.False(r.UsedRecycleBin);
        Assert.Equal("new", nas.Text("/sja/out/a.txt"));
        Assert.Contains(nas.Calls, c => c.EndsWith("overwrite=True"));
        Assert.Empty(RealDeletes(nas)); // never a delete-then-write without a bin
    }

    [Fact]
    public async Task A_leftover_recycle_folder_of_a_switched_off_bin_does_not_count_as_a_bin()
    {
        // "#recycle" is still there, but deleting no longer lands in it: the old copy would be gone for good.
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/in/a.txt", "new").File("/sja/out/a.txt", "old");
        nas.BinOff.Add("sja");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var c = Assert.Single(await place.FindConflictsAsync(user, "spj", ["/sja/in/a.txt"], "/sja/out", move: true, restore: false, default));
        Assert.False(c.RecycleBin);
        await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out", replace: ["/sja/in/a.txt"]), default));
        Assert.Equal("old", nas.Text("/sja/out/a.txt"));
        Assert.Empty(nas.Under("/sja/out").Where(p => p.Contains(".ipop-bin-probe"))); // the probe cleaned up after itself
    }

    [Fact]
    public async Task The_bin_probe_leaves_nothing_behind_in_the_share_or_the_bin()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/KPI/2026/in/a.txt").File("/sja/KPI/2026/out/a.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;
        var before = nas.Under("/sja").ToList();

        Assert.True((await place.FindConflictsAsync(user, "spj", ["/sja/KPI/2026/in/a.txt"], "/sja/KPI/2026/out", true, false, default)).Single().RecycleBin);

        Assert.Equal(before, nas.Under("/sja").ToList()); // same tree: no probe folder, and no empty #recycle/KPI/2026 either
    }

    [Fact]
    public async Task The_probe_runs_at_the_share_root_so_the_bin_needs_no_mirror_folders()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/KPI/2026/in/a.txt").File("/sja/KPI/2026/out/a.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        await place.FindConflictsAsync(user, "spj", ["/sja/KPI/2026/in/a.txt"], "/sja/KPI/2026/out", true, false, default);

        var probes = nas.Calls.Where(c => c.StartsWith("ensure") && c.Contains(".ipop-bin-probe")).ToList();
        Assert.Single(probes);
        Assert.StartsWith("ensure /sja/.ipop-bin-probe-", probes[0]); // not inside /sja/KPI/2026/out
    }

    [Fact]
    public async Task A_user_who_cannot_create_at_the_share_root_is_probed_in_the_destination_and_the_bin_is_tidied_again()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/KPI/2026/in/a.txt").File("/sja/KPI/2026/out/a.txt");
        nas.NoCreateAtRoot.Add("sja");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;
        var before = nas.Under("/sja").ToList();

        var c = Assert.Single(await place.FindConflictsAsync(user, "spj", ["/sja/KPI/2026/in/a.txt"], "/sja/KPI/2026/out", true, false, default));

        Assert.True(c.RecycleBin); // the fallback still proves the bin
        Assert.Equal(2, nas.ProbeCount);
        Assert.Equal(before, nas.Under("/sja").ToList()); // #recycle/KPI, #recycle/KPI/2026, #recycle/KPI/2026/out were removed again
    }

    [Fact]
    public async Task The_probe_never_removes_bin_folders_that_were_already_there()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/KPI/out/a.txt").File("/sja/KPI/in/a.txt").File("/sja/#recycle/KPI/old.txt", "deleted earlier");
        nas.NoCreateAtRoot.Add("sja");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        await place.FindConflictsAsync(user, "spj", ["/sja/KPI/in/a.txt"], "/sja/KPI/out", true, false, default);

        Assert.Equal("deleted earlier", nas.Text("/sja/#recycle/KPI/old.txt")); // someone's real recycled file, and its folder, stay
        Assert.False(nas.Exists("/sja/#recycle/KPI/out"));                      // the one the probe made is gone
    }

    [Fact]
    public async Task An_upload_into_a_folder_without_a_clash_never_runs_the_probe()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/d/existing.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var c = await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["new1.txt", "new2.txt"], default);

        Assert.Empty(c);
        Assert.Equal(0, nas.ProbeCount);
        Assert.DoesNotContain(nas.Calls, x => x.StartsWith("delete"));
    }

    [Fact]
    public async Task The_probe_runs_once_per_share_for_a_while_and_again_after_the_answer_goes_stale()
    {
        var clock = DateTimeOffset.Parse("2026-12-15T10:00:00Z");
        var nas = new FakeNas().Share("sja", bin: true).Share("home", bin: true)
            .File("/sja/d/a.txt").File("/sja/d/b.txt").File("/home/d/a.txt");
        var cache = new BinProbeCache(() => clock);
        var (_, place, user, db) = FakeNas.Connect(nas, cache); using var _d = db;

        await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["a.txt"], default);
        await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["b.txt"], default);
        await place.UploadAsync(user, "spj", "/sja/d", "a.txt", new MemoryStream("x"u8.ToArray()), UploadConflict.Replace, default);
        Assert.Equal(1, nas.ProbeCount); // three uses of the sja bin, one test delete

        await place.FindNameConflictsAsync(user, "spj", "/home/d", ["a.txt"], default);
        Assert.Equal(2, nas.ProbeCount); // another share is probed on its own

        clock += BinProbeCache.ConfirmedTtl + TimeSpan.FromSeconds(1);
        await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["a.txt"], default);
        Assert.Equal(3, nas.ProbeCount); // the answer is only trusted for a few minutes
    }

    [Fact]
    public async Task The_cache_is_per_user_and_an_unproven_answer_is_retried_sooner()
    {
        var clock = DateTimeOffset.Parse("2026-12-15T10:00:00Z");
        var nas = new FakeNas().Share("sja").File("/sja/d/a.txt"); // no bin: not confirmed
        var cache = new BinProbeCache(() => clock);
        var (_, place, user, db) = FakeNas.Connect(nas, cache); using var _d = db;

        await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["a.txt"], default);
        await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["a.txt"], default);
        Assert.Equal(2, nas.ProbeCount); // one check = share root, then the destination; the second call used the cached "no"

        clock += BinProbeCache.UnconfirmedTtl + TimeSpan.FromSeconds(1);
        await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["a.txt"], default);
        Assert.Equal(4, nas.ProbeCount);

        Assert.False(cache.TryGet(Guid.NewGuid(), "spj", "sja", out _)); // another user has no cached answer
    }

    [Fact]
    public async Task When_the_old_copy_does_not_show_up_in_the_bin_nothing_more_is_written()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/in/a.txt", "new").File("/sja/out/a.txt", "old");
        nas.BinLosesRealFiles = true; // the bin passes the probe, then the real delete does not reach it
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out", replace: ["/sja/in/a.txt"]), default));

        Assert.Equal("bin_not_confirmed", ex.Code);
        Assert.Equal("new", nas.Text("/sja/in/a.txt")); // the incoming file is untouched, so nothing else is lost
    }

    [Fact]
    public async Task Replacing_a_folder_that_contains_the_incoming_item_is_refused_before_anything_is_deleted()
    {
        // Move the file /sja/x/b/b into /sja/x, where the folder /sja/x/b (its own parent) exists.
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/x/b/b", "MINE").File("/sja/x/b/other.txt", "other");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var c = Assert.Single(await place.FindConflictsAsync(user, "spj", ["/sja/x/b/b"], "/sja/x", move: true, restore: false, default));
        Assert.True(c.InsideExisting);
        Assert.True(c.CannotReplace);

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/x/b/b"], "/sja/x", replace: ["/sja/x/b/b"]), default));

        Assert.Equal("replace_ancestor", ex.Code);
        Assert.Equal("MINE", nas.Text("/sja/x/b/b"));
        Assert.Equal("other", nas.Text("/sja/x/b/other.txt"));
        Assert.Empty(RealDeletes(nas));
    }

    [Fact]
    public async Task Keep_both_when_the_new_name_is_taken_meanwhile_retries_and_keeps_every_file()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/r.txt", "MINE").File("/sja/out/r.txt", "theirs");
        var raced = false;
        nas.BeforeCopyMove = (dest, paths) =>
        {
            if (raced || !paths.Any(p => p.Contains(".ipop-keep") && p.EndsWith("r (2).txt"))) return;
            raced = true;
            nas.File("/sja/out/r (2).txt", "RACER"); // someone saves that name just before the move-out
        };
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        await place.PlaceAsync(user, "spj", Move(["/sja/in/r.txt"], "/sja/out", keep: ["/sja/in/r.txt"]), default);

        Assert.Equal("theirs", nas.Text("/sja/out/r.txt"));
        Assert.Equal("RACER", nas.Text("/sja/out/r (2).txt"));
        Assert.Equal("MINE", nas.Text("/sja/out/r (3).txt")); // not lost, not overwritten, not reported as (2)
        Assert.DoesNotContain(nas.Under("/sja/out"), p => p.Contains(".ipop-keep"));
    }

    [Fact]
    public async Task Keep_both_that_never_finds_a_free_name_leaves_the_file_in_scratch_and_says_where()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/r.txt", "MINE").File("/sja/out/r.txt", "theirs");
        nas.BeforeCopyMove = (dest, paths) =>
        {
            var inScratch = paths.FirstOrDefault(p => p.Contains(".ipop-keep") && !p.EndsWith("/r.txt"));
            if (inScratch is not null) nas.File(FilePaths.Combine("/sja/out", FilePaths.NameOf(inScratch)), "RACER"); // always taken
        };
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/r.txt"], "/sja/out", keep: ["/sja/in/r.txt"]), default));

        Assert.Equal("keep_both_incomplete", ex.Code);
        Assert.Equal(502, ex.Status);
        var kept = nas.Under("/sja/out").Where(p => p.Contains(".ipop-keep") && !FilePaths.NameOf(p).StartsWith(".ipop-keep")).ToList();
        Assert.Single(kept);                       // the user's file is still there...
        Assert.Equal("MINE", nas.Text(kept[0]));
        Assert.Contains(".ipop-keep", ex.Message); // ...and the message says where
        Assert.Empty(RealDeletes(nas));
    }

    [Fact]
    public async Task Keep_both_whose_rename_fails_does_not_delete_the_scratch_folder_or_the_file_in_it()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/r.txt", "MINE").File("/sja/out/r.txt", "theirs");
        nas.FailRename.Add("r.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/r.txt"], "/sja/out", keep: ["/sja/in/r.txt"]), default));

        Assert.Equal("keep_both_incomplete", ex.Code);
        var inScratch = nas.Under("/sja/out").Single(p => p.Contains(".ipop-keep") && p.EndsWith("/r.txt"));
        Assert.Equal("MINE", nas.Text(inScratch));
        Assert.Contains(FilePaths.ParentOf(inScratch), ex.Message);
        Assert.Empty(RealDeletes(nas));
        Assert.Equal("theirs", nas.Text("/sja/out/r.txt"));
    }

    [Theory]
    [InlineData("scratch")]   // the NAS job outlives the wait on the first step
    [InlineData("moveout")]   // ... or on the last step
    public async Task Keep_both_when_the_job_outlives_the_wait_reports_failure_and_deletes_nothing(string step)
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/r.txt", "MINE").File("/sja/out/r.txt", "theirs");
        nas.StillRunningFor = dest => step == "scratch" ? dest.Contains(".ipop-keep") : dest == "/sja/out";
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/r.txt"], "/sja/out", keep: ["/sja/in/r.txt"]), default));

        Assert.Equal("keep_both_incomplete", ex.Code);
        Assert.Empty(RealDeletes(nas));
        Assert.Contains(nas.Under("/sja").Where(p => !p.EndsWith("/theirs")), p => nas.Exists(p) && nas.Text(p) == "MINE"); // the user's file still exists somewhere
    }

    [Fact]
    public async Task A_plain_move_that_the_nas_skipped_is_reported_not_counted_as_done()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/a.txt", "MINE").Dir("/sja/out");
        nas.BeforeCopyMove = (dest, paths) => nas.File("/sja/out/a.txt", "RACER"); // taken between the check and the move
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() => place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out"), default));

        Assert.Equal("not_placed", ex.Code);
        Assert.Equal("MINE", nas.Text("/sja/in/a.txt")); // still where it was
        Assert.Equal("RACER", nas.Text("/sja/out/a.txt"));
    }

    [Fact]
    public async Task A_plain_move_that_outlives_the_wait_is_not_reported_as_done()
    {
        var nas = new FakeNas().Share("sja").File("/sja/in/a.txt").Dir("/sja/out");
        nas.StillRunningFor = _ => true;
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;
        var ex = await Assert.ThrowsAsync<SynoException>(() => place.PlaceAsync(user, "spj", Move(["/sja/in/a.txt"], "/sja/out"), default));
        Assert.Equal(HttpSynologyGateway.StillRunning, ex.Code);
    }

    [Fact]
    public void UniqueName_keeps_a_double_extension_together()
        => Assert.Equal("backup (2).tar.gz", FilePaths.UniqueName("backup.tar.gz", ["backup.tar.gz"], false));

    [Fact]
    public async Task A_copy_into_its_own_folder_can_only_keep_both()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/d/a.txt", "x");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var conflicts = await place.FindConflictsAsync(user, "spj", ["/sja/d/a.txt"], "/sja/d", move: false, restore: false, default);
        Assert.True(Assert.Single(conflicts).Self);

        // "Replace" would delete the very file being copied: it is treated as Keep both.
        var r = await place.PlaceAsync(user, "spj", Copy(["/sja/d/a.txt"], "/sja/d", replace: ["/sja/d/a.txt"]), default);
        Assert.Equal(1, r.KeptBoth);
        Assert.Equal("x", nas.Text("/sja/d/a.txt"));
        Assert.Equal("x", nas.Text("/sja/d/a (2).txt"));
    }

    [Fact]
    public async Task Moving_an_item_into_its_own_folder_is_a_quiet_no_op()
    {
        var nas = new FakeNas().Share("sja").File("/sja/d/a.txt", "x");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        Assert.Empty(await place.FindConflictsAsync(user, "spj", ["/sja/d/a.txt"], "/sja/d", move: true, restore: false, default));
        var r = await place.PlaceAsync(user, "spj", Move(["/sja/d/a.txt"], "/sja/d"), default);
        Assert.Equal(1, r.Skipped);
        Assert.Equal("x", nas.Text("/sja/d/a.txt"));
    }

    [Fact]
    public async Task A_folder_cannot_go_into_itself_or_below_itself()
    {
        var nas = new FakeNas().Share("sja").Dir("/sja/a/b");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() => place.PlaceAsync(user, "spj", Move(["/sja/a"], "/sja/a/b"), default));
        Assert.Equal("invalid_target", ex.Code);
    }

    [Fact]
    public async Task Replacing_a_folder_with_a_folder_is_refused_server_side_it_must_merge()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/in/E/x.txt").File("/sja/out/E/y.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.PlaceAsync(user, "spj", Move(["/sja/in/E"], "/sja/out", replace: ["/sja/in/E"]), default));
        Assert.Equal("merge_required", ex.Code);
        Assert.True(nas.Exists("/sja/out/E/y.txt"));
    }

    [Fact]
    public async Task Merging_a_folder_moves_its_files_and_removes_the_emptied_source_only()
    {
        // The page merges folder E by asking about each file: x is new, y clashes and is skipped, z clashes and is kept both.
        var nas = new FakeNas().Share("sja", bin: true)
            .File("/sja/in/E/x.txt", "x-in").File("/sja/in/E/y.txt", "y-in").File("/sja/in/E/z.txt", "z-in")
            .File("/sja/out/E/y.txt", "y-out").File("/sja/out/E/z.txt", "z-out");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        await place.PlaceAsync(user, "spj", Move(["/sja/in/E/x.txt", "/sja/in/E/z.txt"], "/sja/out/E", keep: ["/sja/in/E/z.txt"], cleanup: ["/sja/in/E"]), default);

        Assert.Equal("x-in", nas.Text("/sja/out/E/x.txt"));
        Assert.Equal("z-in", nas.Text("/sja/out/E/z (2).txt"));
        Assert.Equal("y-out", nas.Text("/sja/out/E/y.txt"));
        Assert.Equal("y-in", nas.Text("/sja/in/E/y.txt")); // skipped: still in the source folder
        Assert.True(nas.Exists("/sja/in/E"));              // so the source folder is NOT deleted

        // Once nothing is left, the merged source folder goes.
        await place.PlaceAsync(user, "spj", Move(["/sja/in/E/y.txt"], "/sja/out/E", keep: ["/sja/in/E/y.txt"], cleanup: ["/sja/in/E"]), default);
        Assert.False(nas.Exists("/sja/in/E"));
        Assert.Equal("y-in", nas.Text("/sja/out/E/y (2).txt"));
    }

    [Fact]
    public async Task Conflict_check_describes_both_sides_and_the_bin()
    {
        var nas = new FakeNas().Share("sja", bin: true).Share("plain")
            .File("/sja/in/a.txt", "12345", 2000).File("/sja/out/a.txt", "123", 1000).File("/sja/in/F/f.txt").File("/sja/out/F/g.txt").File("/sja/out/F/h.txt").Dir("/plain/x");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var c = await place.FindConflictsAsync(user, "spj", ["/sja/in/a.txt", "/sja/in/F"], "/sja/out", move: true, restore: false, default);

        var file = c.Single(x => x.Name == "a.txt");
        Assert.Equal(5, file.Incoming.Size);
        Assert.Equal(3, file.Existing.Size);
        Assert.Equal(2000, file.Incoming.Mtime);
        Assert.True(file.RecycleBin);
        var folder = c.Single(x => x.Name == "F");
        Assert.True(folder.Incoming.IsDir && folder.Existing.IsDir);
        Assert.Equal(1, folder.Incoming.Items);
        Assert.Equal(2, folder.Existing.Items);

        nas.File("/plain/in/a.txt").File("/plain/x/a.txt");
        var noBin = await place.FindConflictsAsync(user, "spj", ["/plain/in/a.txt"], "/plain/x", move: true, restore: false, default);
        Assert.False(Assert.Single(noBin).RecycleBin);
    }

    [Fact]
    public async Task Put_back_restores_to_the_original_folder_and_creates_missing_parents()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/#recycle/KPI/2026/a.xlsx", "a").File("/sja/#recycle/top.txt", "t");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        await place.PlaceAsync(user, "spj", Restore(["/sja/#recycle/KPI/2026/a.xlsx", "/sja/#recycle/top.txt"]), default);

        Assert.Equal("a", nas.Text("/sja/KPI/2026/a.xlsx")); // not /sja/a.xlsx
        Assert.Equal("t", nas.Text("/sja/top.txt"));
        Assert.False(nas.Exists("/sja/#recycle/KPI/2026/a.xlsx"));
    }

    [Fact]
    public async Task Put_back_onto_a_live_file_asks_and_never_overwrites_it()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/#recycle/KPI/a.xlsx", "deleted").File("/sja/KPI/a.xlsx", "live");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var c = Assert.Single(await place.FindConflictsAsync(user, "spj", ["/sja/#recycle/KPI/a.xlsx"], null, move: true, restore: true, default));
        Assert.Equal("/sja/KPI", c.DestDir);
        await Assert.ThrowsAsync<FileConflictException>(() => place.PlaceAsync(user, "spj", Restore(["/sja/#recycle/KPI/a.xlsx"]), default));
        Assert.Equal("live", nas.Text("/sja/KPI/a.xlsx"));

        await place.PlaceAsync(user, "spj", Restore(["/sja/#recycle/KPI/a.xlsx"], keep: ["/sja/#recycle/KPI/a.xlsx"]), default);
        Assert.Equal("live", nas.Text("/sja/KPI/a.xlsx"));
        Assert.Equal("deleted", nas.Text("/sja/KPI/a (2).xlsx"));
    }

    [Fact]
    public async Task Put_back_refuses_a_path_that_is_not_in_a_bin()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/a.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;
        var ex = await Assert.ThrowsAsync<FilePlacementException>(() => place.PlaceAsync(user, "spj", Restore(["/sja/a.txt"]), default));
        Assert.Equal("not_in_bin", ex.Code);
    }

    [Fact]
    public async Task Empty_bin_deletes_one_share_in_batches()
    {
        var nas = new FakeNas().Share("sja", bin: true).Share("home", bin: true);
        for (var i = 0; i < 60; i++) nas.File($"/sja/#recycle/f{i}.txt");
        nas.File("/home/#recycle/keep.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.EmptyBinAsync(user, "spj", "sja", null, default);

        Assert.Equal(new EmptyBinResult(60, 0, 60), r);
        Assert.Equal(3, nas.DeleteManyCalls); // 25 + 25 + 10, not 60 calls
        Assert.Empty(nas.Under("/sja/#recycle"));
        Assert.True(nas.Exists("/home/#recycle/keep.txt")); // another share is untouched
    }

    [Fact]
    public async Task Empty_bin_only_deletes_what_the_user_was_shown()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/#recycle/a.txt").File("/sja/#recycle/b.txt").File("/sja/#recycle/new.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.EmptyBinAsync(user, "spj", "/sja/", ["/sja/#recycle/a.txt", "/sja/#recycle/b.txt", "/sja/KPI/live.txt"], default);

        Assert.Equal(2, r.Deleted);
        Assert.True(nas.Exists("/sja/#recycle/new.txt"));   // arrived after the confirmation
        Assert.False(nas.Exists("/sja/#recycle/a.txt"));
    }

    [Fact]
    public async Task Empty_bin_reports_the_items_it_could_not_delete()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/#recycle/a.txt").File("/sja/#recycle/locked.txt").File("/sja/#recycle/c.txt");
        nas.FailDelete.Add("/sja/#recycle/locked.txt");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var r = await place.EmptyBinAsync(user, "spj", "sja", null, default);

        Assert.Equal(new EmptyBinResult(2, 1, 3), r);
        Assert.True(nas.Exists("/sja/#recycle/locked.txt"));
        Assert.False(nas.Exists("/sja/#recycle/c.txt")); // one bad item did not stop the rest
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("..")]
    [InlineData("sja/KPI")]
    [InlineData("#recycle")]
    public async Task Empty_bin_needs_exactly_one_share(string share)
    {
        var nas = new FakeNas().Share("sja", bin: true);
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;
        var ex = await Assert.ThrowsAsync<FilePlacementException>(() => place.EmptyBinAsync(user, "spj", share, null, default));
        Assert.Equal("invalid_share", ex.Code);
    }

    [Fact]
    public async Task Upload_without_a_decision_never_overwrites()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/d/a.txt", "old");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        await Assert.ThrowsAsync<FileConflictException>(() =>
            place.UploadAsync(user, "spj", "/sja/d", "a.txt", new MemoryStream("new"u8.ToArray()), UploadConflict.Fail, default));
        Assert.Equal("old", nas.Text("/sja/d/a.txt"));
        Assert.Contains("upload /sja/d/a.txt overwrite=False", nas.Calls);
    }

    [Fact]
    public async Task Upload_replace_sends_the_old_file_to_the_bin_and_keep_both_picks_the_next_name()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/d/a.txt", "old");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var kept = await place.UploadAsync(user, "spj", "/sja/d", "a.txt", new MemoryStream("mid"u8.ToArray()), UploadConflict.KeepBoth, default);
        Assert.Equal("a (2).txt", kept);
        Assert.Equal("old", nas.Text("/sja/d/a.txt"));
        Assert.Equal("mid", nas.Text("/sja/d/a (2).txt"));

        var name = await place.UploadAsync(user, "spj", "/sja/d", "a.txt", new MemoryStream("new"u8.ToArray()), UploadConflict.Replace, default);
        Assert.Equal("a.txt", name);
        Assert.Equal("new", nas.Text("/sja/d/a.txt"));
        Assert.Equal("old", nas.Text("/sja/#recycle/d/a.txt"));
    }

    [Fact]
    public async Task Upload_replace_needs_the_users_yes_when_the_bin_cannot_be_confirmed()
    {
        var nas = new FakeNas().Share("sja").File("/sja/d/a.txt", "old");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var ex = await Assert.ThrowsAsync<FilePlacementException>(() =>
            place.UploadAsync(user, "spj", "/sja/d", "a.txt", new MemoryStream("new"u8.ToArray()), UploadConflict.Replace, default));
        Assert.Equal("no_recycle_bin", ex.Code);
        Assert.Equal("old", nas.Text("/sja/d/a.txt"));

        await place.UploadAsync(user, "spj", "/sja/d", "a.txt", new MemoryStream("new"u8.ToArray()), UploadConflict.ReplaceWithoutBin, default);
        Assert.Equal("new", nas.Text("/sja/d/a.txt"));
        Assert.Empty(RealDeletes(nas));
    }

    [Fact]
    public async Task Bulk_zip_names_a_folder_with_zip_and_does_not_collide_duplicates()
    {
        var nas = new FakeNas().Share("sja").File("/sja/a/report.txt", "1").File("/sja/b/report.txt", "2").Dir("/sja/a/Evidence");
        nas.File("/sja/a/Evidence/x.txt");
        var (svc, _, user, db) = FakeNas.Connect(nas); using var _d = db;

        using var ms = new MemoryStream();
        var outcome = await BulkZip.BuildAsync(svc, user, "spj", ["/sja/a/report.txt", "/sja/b/report.txt", "/sja/a/Evidence"], ms, long.MaxValue, default);

        Assert.Equal(3, outcome.Added);
        ms.Position = 0;
        using var zip = new ZipArchive(ms);
        Assert.Equal(["Evidence.zip", "report (2).txt", "report.txt"], zip.Entries.Select(e => e.FullName).Order().ToArray());
    }

    [Fact]
    public async Task Bulk_zip_fails_loudly_instead_of_skipping_an_unreadable_item()
    {
        var nas = new FakeNas().Share("sja").File("/sja/a/ok.txt").File("/sja/a/secret.txt");
        nas.FailDownload.Add("/sja/a/secret.txt");
        var (svc, _, user, db) = FakeNas.Connect(nas); using var _d = db;

        using var ms = new MemoryStream();
        var ex = await Assert.ThrowsAsync<BulkZipException>(() =>
            BulkZip.BuildAsync(svc, user, "spj", ["/sja/a/ok.txt", "/sja/a/secret.txt"], ms, long.MaxValue, default));
        Assert.Contains("secret.txt", ex.Message);
        Assert.Contains("permission", ex.Message);
    }

    [Fact]
    public async Task Upload_name_check_reports_only_taken_names_with_the_bin_flag()
    {
        var nas = new FakeNas().Share("sja", bin: true).File("/sja/d/a.txt", "123", 1000).File("/sja/d/B.TXT");
        var (_, place, user, db) = FakeNas.Connect(nas); using var _d = db;

        var c = await place.FindNameConflictsAsync(user, "spj", "/sja/d", ["a.txt", "b.txt", "new.txt"], default);

        Assert.Equal(["a.txt", "b.txt"], c.Select(x => x.Name).ToArray()); // case-insensitive, like the NAS
        Assert.True(c[0].RecycleBin);
        Assert.Equal(3, c[0].Existing.Size);
        Assert.Equal("a (2).txt", c[0].KeepBothName);
    }

    [Fact]
    public async Task Bulk_zip_turns_nas_trouble_into_a_handled_error_with_the_file_name()
    {
        var nas = new FakeNas().Share("sja").File("/sja/a/x.txt").File("/sja/a/y.txt").File("/sja/a/z.txt");
        nas.DownloadThrows["/sja/a/x.txt"] = new SynoException("no answer", failure: NasFailure.Unreachable);
        nas.DownloadThrows["/sja/a/y.txt"] = new IOException("connection reset");
        nas.DownloadThrows["/sja/a/z.txt"] = new HttpRequestException("stream ended");
        var (svc, _, user, db) = FakeNas.Connect(nas); using var _d = db;

        foreach (var name in new[] { "x.txt", "y.txt", "z.txt" })
        {
            using var ms = new MemoryStream();
            var ex = await Assert.ThrowsAsync<BulkZipException>(() => BulkZip.BuildAsync(svc, user, "spj", ["/sja/a/" + name], ms, long.MaxValue, default));
            Assert.Contains(name, ex.Message);
        }
    }
}
