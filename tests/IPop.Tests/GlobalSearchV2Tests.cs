using System.Text.Json;
using IPop.Application.Calls;
using IPop.Application.Search;
using IPop.Core.Entities;
using IPop.Infrastructure.Calls;
using IPop.Infrastructure.Search;
using IPop.Infrastructure.Search.Providers;
using Xunit;

namespace IPop.Tests;

/// Global search v2 (item 205), server side: "Frequently contacted" from the caller's own DMs and calls, the People preview
/// facts (position and NIK for an admin only, never in a non-admin payload) and the People paging contract of PR #80.
public class GlobalSearchV2Tests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private static Guid Dm(TestDb t, User me, User other, int messages, DateTime? at = null)
    {
        var room = t.AddRoom();
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, other.Id);
        for (var i = 0; i < messages; i++) t.AddMessage(room.Id, i % 2 == 0 ? me.Id : other.Id, "hi", at: (at ?? Now.AddDays(-1)).AddMinutes(i));
        return room.Id;
    }

    private static void Call(TestDb t, User me, User peer, DateTime at)
    {
        var id = Guid.NewGuid();
        t.Db.CallRooms.Add(new CallRoom { Id = id, CreatorId = me.Id, Kind = "user", Status = "ended", StartedAt = at, EstablishedAt = at, EndedAt = at.AddMinutes(1) });
        t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = id, UserId = peer.Id, Status = "accepted", JoinedAt = at });
        t.Db.CallParticipants.Add(new CallParticipant { Id = Guid.NewGuid(), CallId = id, UserId = me.Id, Status = "accepted", JoinedAt = at });
        t.Db.CallHistories.Add(new CallHistory { Id = Guid.NewGuid(), CallId = id, PerformerId = me.Id, Direction = "outgoing", Result = "completed", DurationSeconds = 60, StartedAt = at, EndedAt = at.AddMinutes(1) });
        t.Db.SaveChanges();
    }

    [Fact]
    public async Task Frequent_contacts_rank_chat_and_calls_of_the_last_30_days_then_fill_with_recent_dms()
    {
        using var t = new TestDb();
        var me = t.AddUser("FC_ME");
        var chatty = t.AddUser("FC_CHAT"); chatty.Name = "Chatty Person";
        var caller = t.AddUser("FC_CALL"); caller.Name = "Caller Person";
        var old = t.AddUser("FC_OLD"); old.Name = "Old Person";
        var stranger = t.AddUser("FC_X"); var s2 = t.AddUser("FC_Y");
        t.Db.SaveChanges();
        Dm(t, me, chatty, 5);                                   // 5 messages this week
        Call(t, me, caller, Now.AddDays(-2)); Call(t, me, caller, Now.AddDays(-3));   // 2 calls = 6 points
        Dm(t, me, old, 40, Now.AddDays(-60));                   // lots, but outside the window: only fills the list
        Dm(t, stranger, s2, 50);                                // someone else's DM is never read

        var list = await FrequentContactsQuery.TopAsync(t.Verify(), me.Id, chat: true, calls: true, Now, Ct);

        Assert.Equal(["Caller Person", "Chatty Person", "Old Person"], list.Select(c => c.Name));
        Assert.DoesNotContain(list, c => c.Id == stranger.Id || c.Id == s2.Id || c.Id == me.Id);
        Assert.Equal(chatty.Id.ToString(), list[1].ChatKey);    // ordinary user: the user id, never the NIK
        Assert.All(list, c => Assert.False(string.IsNullOrEmpty(c.AvatarColor)));
    }

    [Fact]
    public async Task Frequent_contacts_respect_permissions_hidden_dms_inactive_people_and_the_limit_of_six()
    {
        using var t = new TestDb();
        var me = t.AddUser("FL_ME");
        var people = Enumerable.Range(0, 8).Select(i => t.AddUser($"FL_{i}")).ToList();
        for (var i = 0; i < people.Count; i++) Dm(t, me, people[i], i + 1);
        var gone = t.AddUser("FL_GONE", active: false); Dm(t, me, gone, 30);
        var hiddenPeer = t.AddUser("FL_HID"); var hiddenRoom = Dm(t, me, hiddenPeer, 20);
        t.AddSettings(me.Id, hiddenRoom, s => s.DeletedAt = Now.AddDays(1));   // deleted for me after its last message
        var caller = t.AddUser("FL_CALL"); Call(t, me, caller, Now.AddDays(-1));

        var all = await FrequentContactsQuery.TopAsync(t.Verify(), me.Id, chat: true, calls: true, Now, Ct);
        Assert.Equal(FrequentContactsQuery.Take, all.Count);
        Assert.Equal(people[7].Id, all[0].Id);
        Assert.DoesNotContain(all, c => c.Id == gone.Id || c.Id == hiddenPeer.Id);

        var noChat = await FrequentContactsQuery.TopAsync(t.Verify(), me.Id, chat: false, calls: true, Now, Ct);
        Assert.Equal([caller.Id], noChat.Select(c => c.Id));
        Assert.Empty(await FrequentContactsQuery.TopAsync(t.Verify(), me.Id, chat: false, calls: false, Now, Ct));
    }

    [Fact]
    public async Task Frequent_contacts_give_an_admin_the_NIK_as_chat_key()
    {
        using var t = new TestDb();
        var admin = t.AddAdmin("FA_ADM");
        var peer = t.AddUser("FA_PEER");
        Dm(t, admin, peer, 2);
        var list = await FrequentContactsQuery.TopAsync(t.Verify(), admin.Id, true, true, Now, Ct);
        Assert.Equal("FA_PEER", Assert.Single(list).ChatKey);
    }

    private static (TestDb T, User Me, User Admin, User Rina) PeopleSeed()
    {
        var t = new TestDb();
        var me = t.AddUser("PV_ME");
        var admin = t.AddAdmin("PV_ADM");
        var rina = t.AddUser("PV_RINA"); rina.Name = "Rina Wulandari"; rina.Email = "rina@ipop.co.id";
        rina.Position = "Asst. Manager 1"; rina.HrisPosition = "Asst. Manager 1";
        var d = t.EnsureDepartment("ICT", "ICT"); rina.DepartmentId = d.Id;
        t.Db.SaveChanges();
        return (t, me, admin, rina);
    }

    [Fact]
    public async Task People_preview_facts_carry_position_and_NIK_for_an_admin_only()
    {
        var (t, me, admin, rina) = PeopleSeed();
        using var _ = t;
        var asUser = (await new DirectorySearchProvider(t.Verify()).SearchAsync(new SearchQuery(me.Id, "rina", 1, 20), Ct)).Items.Single();
        Assert.NotNull(asUser.Person);
        Assert.Equal("rina@ipop.co.id", asUser.Person!.Email);
        Assert.Equal("ICT", asUser.Person.Department);
        Assert.Null(asUser.Person.Position);
        Assert.Null(asUser.Person.Nik);
        Assert.Equal(rina.Id.ToString(), asUser.Nik);
        // The whole non-admin payload, as JSON: neither the NIK nor the job title appears anywhere.
        var json = JsonSerializer.Serialize(asUser);
        Assert.DoesNotContain("PV_RINA", json);
        Assert.DoesNotContain("Asst. Manager", json);

        var asAdmin = (await new DirectorySearchProvider(t.Verify()).SearchAsync(new SearchQuery(admin.Id, "rina", 1, 20), Ct)).Items.Single();
        Assert.Equal("Asst. Manager 1", asAdmin.Person!.Position);
        Assert.Equal("PV_RINA", asAdmin.Person.Nik);
    }

    [Fact]
    public async Task The_legacy_one_shot_search_no_longer_sends_a_NIK_to_an_ordinary_user()
    {
        var (t, me, admin, rina) = PeopleSeed();
        using var _ = t;
        var asUser = await new SearchService(t.Verify()).SearchAsync(me.Id, "rina");
        Assert.Equal(rina.Id.ToString(), asUser.Single(r => r.Group == "People").Nik);
        var asAdmin = await new SearchService(t.Verify()).SearchAsync(admin.Id, "rina");
        Assert.Equal("PV_RINA", asAdmin.Single(r => r.Group == "People").Nik);
    }

    [Fact]
    public async Task People_paging_stays_20_a_page_with_the_server_total()
    {
        using var t = new TestDb();
        var me = t.AddUser("PG_ME");
        for (var i = 0; i < 23; i++) { var u = t.AddUser($"PG_{i:00}"); u.Name = $"Ratna {i:00}"; }
        t.Db.SaveChanges();
        var svc = new SearchService(t.Verify(), [new DirectorySearchProvider(t.Verify())]);
        var p1 = await svc.SearchModuleAsync(me.Id, SearchModules.Directory, "ratna", 1, PeopleSearch.PageSize);
        Assert.Equal((20, 23, true), (p1!.Items.Count, p1.Total, p1.HasMore));
        var p2 = await svc.SearchModuleAsync(me.Id, SearchModules.Directory, "ratna", 2, PeopleSearch.PageSize);
        Assert.Equal((3, false), (p2!.Items.Count, p2.HasMore));
        Assert.All(p1.Items.Concat(p2.Items), h => Assert.Null(h.Person!.Nik));
    }

    [Fact]
    public async Task A_call_can_be_started_by_user_id_for_callers_without_a_NIK()
    {
        using var t = new TestDb();
        var a = t.AddUser("CI_A"); var b = t.AddUser("CI_B");
        var r = await new CallService(t.Verify()).CreateCallAsync(a.Id, new CreateCallRequest(b.Id.ToString()), Ct);
        Assert.NotNull(r.Room);
        var missing = await new CallService(t.Verify()).CreateCallAsync(a.Id, new CreateCallRequest(Guid.NewGuid().ToString()), Ct);
        Assert.Null(missing.Room);
    }
}
