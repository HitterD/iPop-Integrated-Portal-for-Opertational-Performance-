using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Search;
using IPop.Infrastructure.Search.Providers;
using Xunit;

namespace IPop.Tests;

/// People search: every match, ranked exact › starts with › word starts with › contains › email,
/// alphabetical inside a tier, paged with the total from the server.
public class ChatPeopleSearchTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static User Person(TestDb t, string nik, string name, string? email = null, string? dept = null, string? division = null)
    {
        var u = t.AddUser(nik);
        u.Name = name;
        u.Email = email ?? $"{nik.ToLowerInvariant()}@t.co";
        if (dept is not null) u.DepartmentId = t.EnsureDepartment(dept, dept).Id;
        if (division is not null)
        {
            var d = t.Db.Divisions.FirstOrDefault(x => x.Code == "DV-" + division)
                ?? t.Db.Divisions.Add(new Division { Id = Guid.NewGuid(), Code = "DV-" + division, Name = division }).Entity;
            u.DivisionId = d.Id;
        }
        t.Db.SaveChanges();
        return u;
    }

    private static async Task<List<string>> NamesAsync(TestDb t, string q, int skip = 0, int take = 50, Guid? exclude = null, Guid? dmOf = null)
    {
        var (rows, _) = await PeopleSearchQuery.PageAsync(t.Verify(), q, skip, take, exclude, dmOf, Ct);
        return rows.Select(r => r.Name).ToList();
    }

    [Fact]
    public async Task Ranks_exact_then_starts_with_then_word_starts_then_contains_then_email_each_alphabetical()
    {
        using var t = new TestDb();
        Person(t, "P1", "Andi Suratna");                      // contains
        Person(t, "P2", "Ayu Ratnawati");                     // a word starts with it
        Person(t, "P3", "Ratna Wulandari");                   // starts with it
        Person(t, "P4", "Bayu Pratnaya");                     // contains
        Person(t, "P5", "Dewi Ratnasari");                    // a word starts with it
        Person(t, "P6", "Ratna");                             // exact
        Person(t, "P7", "Indah Permatasari", "ratna.indah@ipop.co.id"); // email only
        Person(t, "P8", "Ratna Dewi");                        // starts with it
        Person(t, "P9", "Somebody Else");                     // no match

        var names = await NamesAsync(t, "ratna");

        Assert.Equal(["Ratna", "Ratna Dewi", "Ratna Wulandari", "Ayu Ratnawati", "Dewi Ratnasari", "Andi Suratna", "Bayu Pratnaya", "Indah Permatasari"], names);
    }

    [Fact]
    public async Task Multi_word_query_ranks_the_full_name_before_a_word_inside_a_longer_name()
    {
        using var t = new TestDb();
        Person(t, "M1", "Putu Ratna Dewi");
        Person(t, "M2", "Ratna Dewi");
        Person(t, "M3", "Ratna Dewina");

        Assert.Equal(["Ratna Dewi", "Ratna Dewina", "Putu Ratna Dewi"], await NamesAsync(t, "ratna dewi"));
    }

    [Fact]
    public async Task Pages_of_twenty_cover_every_match_and_the_total_is_the_full_count()
    {
        using var t = new TestDb();
        for (var i = 0; i < 45; i++) Person(t, $"Q{i:00}", $"Ratna Member {i:00}");
        Person(t, "QX", "Somebody Else");

        var (p1, total) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna", 0, 20, null, null, Ct);
        var (p2, _) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna", 20, 20, null, null, Ct);
        var (p3, _) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna", 40, 20, null, null, Ct);

        Assert.Equal(45, total);
        Assert.Equal([20, 20, 5], [p1.Count, p2.Count, p3.Count]);
        var all = p1.Concat(p2).Concat(p3).Select(r => r.Id).ToList();
        Assert.Equal(45, all.Distinct().Count());
        Assert.Equal("Ratna Member 00", p1[0].Name);
        Assert.Equal("Ratna Member 44", p3[^1].Name);
    }

    [Fact]
    public async Task Inactive_people_are_not_listed_and_the_caller_can_be_left_out()
    {
        using var t = new TestDb();
        var me = Person(t, "I1", "Ratna Me");
        Person(t, "I2", "Ratna Gone");
        t.Db.Users.First(u => u.Nik == "I2").IsActive = false; t.Db.SaveChanges();
        Person(t, "I3", "Ratna Other");

        Assert.Equal(["Ratna Me", "Ratna Other"], await NamesAsync(t, "ratna"));
        Assert.Equal(["Ratna Other"], await NamesAsync(t, "ratna", exclude: me.Id));
    }

    [Fact]
    public async Task Excludes_people_the_caller_already_has_a_visible_dm_with_and_counts_without_them()
    {
        using var t = new TestDb();
        var me = Person(t, "D0", "Caller");
        var withDm = Person(t, "D1", "Ratna Has Dm");
        var archived = Person(t, "D2", "Ratna Archived");
        var left = Person(t, "D3", "Ratna Left Dm");
        Person(t, "D4", "Ratna Fresh");
        var dm = t.AddRoom("dm"); t.AddMember(dm.Id, me.Id); t.AddMember(dm.Id, withDm.Id);
        var arch = t.AddRoom("dm"); t.AddMember(arch.Id, me.Id); t.AddMember(arch.Id, archived.Id);
        t.AddSettings(me.Id, arch.Id, s => s.IsArchived = true);
        var gone = t.AddRoom("dm"); t.AddMember(gone.Id, me.Id, leftAt: DateTime.UtcNow); t.AddMember(gone.Id, left.Id);

        var (rows, total) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna", 0, 20, me.Id, me.Id, Ct);

        Assert.Equal(3, total);
        Assert.Equal(["Ratna Archived", "Ratna Fresh", "Ratna Left Dm"], rows.Select(r => r.Name));
    }

    [Fact]
    public async Task A_dm_deleted_for_me_with_no_newer_message_does_not_hide_the_person()
    {
        using var t = new TestDb();
        var me = Person(t, "H0", "Caller");
        var other = Person(t, "H1", "Ratna Hidden Dm");
        var dm = t.AddRoom("dm"); t.AddMember(dm.Id, me.Id); t.AddMember(dm.Id, other.Id);
        t.AddSettings(me.Id, dm.Id, s => s.DeletedAt = DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(["Ratna Hidden Dm"], await NamesAsync(t, "ratna", exclude: me.Id, dmOf: me.Id));
    }

    [Fact]
    public async Task Rows_carry_department_and_division_and_only_twins_in_the_same_unit_get_a_mark_and_it_is_the_email_not_the_nik()
    {
        using var t = new TestDb();
        Person(t, "T1", "Ratna Dewi", dept: "Finance", division: "Accounting");
        Person(t, "T2", "Ratna Dewi", dept: "Production", division: "Assembly Line 2");
        Person(t, "T3", "Ratna Dewi", dept: "Production", division: "Assembly Line 2");
        Person(t, "T4", "Ratna Solo", dept: "ICT");

        var (rows, _) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna", 0, 20, null, null, Ct);

        var finance = rows.Single(r => r.Nik == "T1");
        Assert.Equal(("Finance", "Accounting", (string?)null), (finance.Department, finance.Division, finance.Mark));
        Assert.Equal("t2@t.co", rows.Single(r => r.Nik == "T2").Mark);
        Assert.Equal("t3@t.co", rows.Single(r => r.Nik == "T3").Mark);
        Assert.All(rows, r => Assert.DoesNotContain("NIK", r.Mark ?? ""));   // office rule: no NIK printed for ordinary users
        var solo = rows.Single(r => r.Nik == "T4");
        Assert.Equal(("ICT", (string?)null, (string?)null), (solo.Department, solo.Division, solo.Mark));
    }

    [Fact]
    public async Task Twins_are_flagged_even_when_the_other_twin_is_on_a_different_page()
    {
        using var t = new TestDb();
        Person(t, "W1", "Ratna Dewi", dept: "Production", division: "Line 2");
        for (var i = 0; i < 25; i++) Person(t, $"WX{i:00}", $"Ratna Dewi Extra {i:00}");
        Person(t, "W2", "Ratna Dewi", dept: "Production", division: "Line 2");

        var (page1, _) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna dewi", 0, 2, null, null, Ct);

        Assert.Equal(["W1", "W2"], page1.Select(r => r.Nik));
        Assert.All(page1, r => Assert.NotNull(r.Mark));
    }

    [Fact]
    public void Twin_label_is_one_switch_email_by_default_and_blank_without_an_address()
    {
        Assert.Equal(TwinMark.Email, PeopleSearch.Twins);
        Assert.Equal("a@b.co", PeopleSearch.TwinLabel(" a@b.co ", "19-0101"));
        Assert.Null(PeopleSearch.TwinLabel(null, "19-0101"));
        Assert.Null(PeopleSearch.TwinLabel("  ", "19-0101"));
    }

    [Fact]
    public void Line_joins_department_and_division_and_skips_whichever_is_empty()
    {
        Assert.Equal("ICT · IT Infrastructure", PeopleSearch.Line("ICT", "IT Infrastructure"));
        Assert.Equal("ICT", PeopleSearch.Line("ICT", null));
        Assert.Equal("Accounting", PeopleSearch.Line("  ", "Accounting"));
        Assert.Equal("", PeopleSearch.Line(null, null));
    }

    [Fact]
    public async Task Ctrl_k_people_module_pages_twenty_at_a_time_and_shows_department_and_division()
    {
        using var t = new TestDb();
        var me = t.AddUser("C0");
        for (var i = 0; i < 23; i++) Person(t, $"C{i + 1:00}", $"Ratna Person {i:00}", dept: "ICT", division: "IT Infrastructure");
        Person(t, "CE", "Indah Permatasari", "ratna.indah@ipop.co.id", dept: "Sales");
        var provider = new DirectorySearchProvider(t.Verify());

        var p1 = await provider.SearchAsync(new SearchQuery(me.Id, "ratna", 1, PeopleSearch.PageSize), Ct);
        var p2 = await provider.SearchAsync(new SearchQuery(me.Id, "ratna", 2, PeopleSearch.PageSize), Ct);

        Assert.Equal(24, p1.Total);
        Assert.True(p1.HasMore);
        Assert.False(p2.HasMore);
        Assert.Equal([20, 4], [p1.Items.Count, p2.Items.Count]);
        Assert.Equal("ICT · IT Infrastructure", p1.Items[0].Subtitle);
        Assert.Null(p1.Items[0].Snippet);                      // matched by name: no email line
        var email = p2.Items.Single(h => h.Title == "Indah Permatasari");
        Assert.Equal("ratna.indah@ipop.co.id", email.Snippet); // matched by email only: the address shows
        Assert.Equal("Sales", email.Subtitle);
    }

    // ---- Office rule: the NIK is for admins only and is not sent to anyone else ----

    private const string SecretNik = "NIK-9917-XQ";

    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Chat_people_payload_has_no_nik_for_a_non_admin_and_has_it_for_an_admin()
    {
        using var t = new TestDb();
        Person(t, SecretNik, "Ratna Dewi", "ratna.dewi@ipop.co.id", dept: "Finance", division: "Accounting");
        Person(t, "OTHER-1", "Ratna Dewi", "ratna.dewi2@ipop.co.id", dept: "Finance", division: "Accounting");
        var (rows, _) = await PeopleSearchQuery.PageAsync(t.Verify(), "ratna", 0, 20, null, null, Ct);

        var ordinary = Json(ChatPeopleEndpoints.Shape(rows, admin: false));
        var admin = Json(ChatPeopleEndpoints.Shape(rows, admin: true));

        Assert.DoesNotContain(SecretNik, ordinary);
        Assert.DoesNotContain("OTHER-1", ordinary);
        Assert.Contains("\"nik\":null", ordinary);
        Assert.Contains("ratna.dewi@ipop.co.id", ordinary);        // the twin tiebreaker (email) is still there
        Assert.Contains(SecretNik, admin);
    }

    [Fact]
    public async Task Ctrl_k_people_hits_carry_no_nik_for_a_non_admin_but_the_user_id_as_link_key()
    {
        using var t = new TestDb();
        var asker = t.AddUser("ASK-1");
        var adminUser = t.AddAdmin("ADM-1");
        var target = Person(t, SecretNik, "Ratna Dewi", "ratna.dewi@ipop.co.id", dept: "Finance");

        var ordinary = await new DirectorySearchProvider(t.Verify()).SearchAsync(new SearchQuery(asker.Id, "ratna", 1, 20), Ct);
        var admin = await new DirectorySearchProvider(t.Verify()).SearchAsync(new SearchQuery(adminUser.Id, "ratna", 1, 20), Ct);

        Assert.DoesNotContain(SecretNik, Json(ordinary));
        Assert.Equal(target.Id.ToString(), ordinary.Items.Single().Nik);   // calendar/invite links accept the user id
        Assert.Equal(SecretNik, admin.Items.Single().Nik);
    }

    [Fact]
    public async Task Only_the_admin_role_may_see_a_nik()
    {
        using var t = new TestDb();
        var admin = t.AddAdmin("A1");
        var hr = t.AddHr("H1");
        var plain = t.AddUser("U1");

        Assert.True(await PeopleViewer.CanSeeNikAsync(t.Verify(), admin.Id, Ct));
        Assert.False(await PeopleViewer.CanSeeNikAsync(t.Verify(), hr.Id, Ct));
        Assert.False(await PeopleViewer.CanSeeNikAsync(t.Verify(), plain.Id, Ct));
    }

    [Theory]
    [InlineData("19-0101")] [InlineData("NIK-9917-XQ")] [InlineData("0001")] [InlineData("")]
    public void The_server_tint_matches_the_avatar_colour_the_client_hashes_from_the_nik(string nik)
    {
        Assert.Equal(IPop.Web.Models.AvatarPalette.For(nik), PeopleAvatar.ColorFor(nik));
    }

    // ---- Query normalisation ----

    [Fact]
    public void Normalize_collapses_spaces_trims_and_caps_the_length()
    {
        Assert.Equal("ratna dewi", PeopleSearch.NormalizeQuery("  ratna \t  dewi  "));
        Assert.Equal("", PeopleSearch.NormalizeQuery(null));
        Assert.Equal("", PeopleSearch.NormalizeQuery("   "));
        var capped = PeopleSearch.NormalizeQuery(new string('a', 400));
        Assert.Equal(PeopleSearch.MaxQueryLength, capped.Length);
        Assert.Equal("abc", PeopleSearch.NormalizeQuery("abc"));
        Assert.False(PeopleSearch.NormalizeQuery(new string('a', 99) + " " + new string('b', 50)).EndsWith(' '));
    }

    [Fact]
    public async Task A_query_with_double_spaces_or_a_huge_tail_still_works()
    {
        using var t = new TestDb();
        Person(t, "N1", "Ratna Dewi");
        Person(t, "N2", "Ratna Wulandari");

        Assert.Equal(["Ratna Dewi"], await NamesAsync(t, "ratna    dewi"));
        Assert.Equal(["Ratna Dewi"], await NamesAsync(t, "  ratna \t dewi "));
        Assert.Empty(await NamesAsync(t, "ratna" + new string('x', 5000)));   // capped, no exception
        var (rows, total) = await PeopleSearchQuery.PageAsync(t.Verify(), "   ", 0, 20, null, null, Ct);
        Assert.Equal((0, 0), (rows.Count, total));
    }

    [Fact]
    public void Normalize_never_cuts_a_surrogate_pair_in_half()
    {
        // 99 letters, then an emoji (two UTF-16 chars) that straddles the 100-char cut
        var q = new string('a', 99) + "😀" + "tail";
        var n = PeopleSearch.NormalizeQuery(q);
        Assert.Equal(new string('a', 99), n);
        Assert.True(n.All(c => !char.IsSurrogate(c)));

        // an emoji that fits whole is kept
        var fits = PeopleSearch.NormalizeQuery(new string('a', 98) + "😀" + "tail");
        Assert.Equal(new string('a', 98) + "😀", fits);
        Assert.Equal(100, fits.Length);
        Assert.True(IsWellFormed(fits));
    }

    private static bool IsWellFormed(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i])) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; i++; }
            else if (char.IsLowSurrogate(s[i])) return false;
        }
        return true;
    }

    [Fact]
    public async Task A_query_cut_inside_an_emoji_is_valid_utf16_and_still_searches()
    {
        using var t = new TestDb();
        Person(t, "S1", "Ratna Dewi");
        var q = new string('a', 99) + "😀" + "zzz";
        Assert.Empty(await NamesAsync(t, q));   // no exception, nothing matches
        Assert.Equal(["Ratna Dewi"], await NamesAsync(t, "ratna"));
    }
}
