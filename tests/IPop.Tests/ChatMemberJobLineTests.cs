using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace IPop.Tests;

/// Chat job line (task C): Department reaches every room member, Position (admin-filled, else HrisPosition) reaches ONLY an Admin caller,
/// and the server does the filtering (office rule 2026-10-01, confirmed by the owner for this feature).
public class ChatMemberJobLineTests
{
    private const string Hris = "HRIS Supervisor Line 2";
    private const string Typed = "Asst. Manager 1";

    // Me (the caller), Hendra (Position typed + HRIS + department), Rina (only HRIS), Dimas (only a department), Eka (nothing).
    private static (TestDb T, ChatRoom Room, User Me, User Hendra, User Rina, User Dimas, User Eka) Seed()
    {
        var t = new TestDb();
        var ict = t.EnsureDepartment("ICT", "ICT");
        var prod = t.EnsureDepartment("PRD", "Production");
        User Make(string nik, string? pos, string? hris, Guid? dept)
        {
            var u = t.AddUser(nik);
            var e = t.Db.Users.Find(u.Id)!; e.Position = pos; e.HrisPosition = hris; e.DepartmentId = dept; t.Db.SaveChanges();
            return e;
        }
        var me = Make("JL_ME", null, null, ict.Id);
        var hendra = Make("JL_HENDRA", Typed, "HRIS Old Title", ict.Id);
        var rina = Make("JL_RINA", "  ", Hris, prod.Id);          // blank typed Position falls back to HRIS
        var dimas = Make("JL_DIMAS", null, null, prod.Id);
        var eka = Make("JL_EKA", null, null, null);
        var room = t.AddRoom("group", "Line 2");
        foreach (var u in new[] { me, hendra, rina, dimas, eka }) t.AddMember(room.Id, u.Id, u == hendra ? "owner" : "member");
        return (t, room, me, hendra, rina, dimas, eka);
    }

    private static MemberDto Of(ChatRoomDto room, User u) => room.Members.Single(m => m.UserId == u.Id);

    [Fact]
    public async Task A_normal_user_gets_Department_for_everyone_and_no_Position_at_all()
    {
        var (t, room, me, hendra, rina, dimas, eka) = Seed();
        using var _ = t;
        var dto = (await new ChatService(t.Verify()).GetRoomAsync(room.Id, me.Id, default))!;

        Assert.All(dto.Members, m => Assert.Null(m.Position));
        Assert.Equal("ICT", Of(dto, hendra).Department);
        Assert.Equal("Production", Of(dto, rina).Department);
        Assert.Equal("Production", Of(dto, dimas).Department);
        Assert.Null(Of(dto, eka).Department);
        Assert.Equal("ICT", Of(dto, me).Department);

        // Not in the JSON the client receives either, whatever the DTO shape: neither title string leaves the server.
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(Typed, json);
        Assert.DoesNotContain(Hris, json);
        Assert.DoesNotContain("HRIS Old Title", json);
    }

    [Fact]
    public async Task An_admin_gets_the_typed_Position_with_HrisPosition_as_the_fallback()
    {
        var (t, room, me, hendra, rina, dimas, eka) = Seed();
        using var _ = t;
        var dto = (await new ChatService(t.Verify()).GetRoomAsync(room.Id, me.Id, default, includePosition: true))!;

        Assert.Equal(Typed, Of(dto, hendra).Position);                 // typed Position wins over HrisPosition
        Assert.Equal(Hris, Of(dto, rina).Position);                    // blank typed Position -> HrisPosition
        Assert.Null(Of(dto, dimas).Position);                          // neither
        Assert.Null(Of(dto, eka).Position);
        Assert.Equal("ICT", Of(dto, hendra).Department);               // admin still gets Department
        Assert.Null(Of(dto, eka).Department);
    }

    [Fact]
    public async Task Room_creation_follows_the_same_rule_for_DMs_groups_and_the_existing_DM_shortcut()
    {
        var (t, _, me, hendra, rina, _, _) = Seed();
        using var __ = t;
        foreach (var admin in new[] { false, true })
        {
            var svc = new ChatService(t.Verify());
            var dm = await svc.CreateDirectRoomAsync(me.Id, hendra.Id, default, admin);
            var again = await svc.CreateDirectRoomAsync(me.Id, hendra.Id, default, admin);       // existing-DM fast path
            var group = await svc.CreateGroupRoomAsync(me.Id, new CreateGroupRequest($"G{admin}", [hendra.Id, rina.Id]), default, admin);
            var existing = await svc.FindExistingDmAsync(me.Id, hendra.Id, default, admin);
            foreach (var room in new[] { dm, again, group, existing! })
            {
                var positions = room.Members.Select(m => m.Position).Where(p => p is not null).ToList();
                if (admin) Assert.Contains(Typed, positions); else Assert.Empty(positions);
                Assert.Contains(room.Members, m => m.Department == "ICT");
            }
        }
    }

    [Fact]
    public async Task Default_calls_are_safe_without_naming_the_flag()
    {
        var (t, room, me, hendra, _, _, _) = Seed();
        using var _ = t;
        var svc = new ChatService(t.Verify());
        Assert.All((await svc.GetRoomAsync(room.Id, me.Id, default))!.Members, m => Assert.Null(m.Position));
        Assert.All((await svc.CreateGroupRoomAsync(me.Id, new CreateGroupRequest("Plain", [hendra.Id, t.AddUser("JL_X").Id]), default)).Members, m => Assert.Null(m.Position));
    }

    [Fact]
    public async Task A_removed_member_is_not_in_the_payload_and_the_caller_must_still_be_a_member()
    {
        var (t, room, me, hendra, _, _, _) = Seed();
        using var _ = t;
        var outsider = t.AddUser("JL_OUT");
        Assert.Null(await new ChatService(t.Verify()).GetRoomAsync(room.Id, outsider.Id, default, includePosition: true));
        var gone = t.Db.ChatRoomMembers.Single(m => m.RoomId == room.Id && m.UserId == hendra.Id); gone.LeftAt = DateTime.UtcNow; t.Db.SaveChanges();
        var dto = (await new ChatService(t.Verify()).GetRoomAsync(room.Id, me.Id, default, includePosition: true))!;
        Assert.DoesNotContain(dto.Members, m => m.Position == Typed);
    }

    [Fact]
    public void Only_an_Admin_principal_may_ask_for_Positions()
    {
        static HttpContext Ctx(params string[] roles) => new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(roles.Select(r => new Claim(ClaimTypes.Role, r)), "test"))
        };
        Assert.True(ChatEndpoints.CanSeePositions(Ctx("Admin")));
        Assert.True(ChatEndpoints.CanSeePositions(Ctx("Employee", "Admin")));
        Assert.False(ChatEndpoints.CanSeePositions(Ctx("Employee")));
        Assert.False(ChatEndpoints.CanSeePositions(Ctx("HR", "Manager")));
        Assert.False(ChatEndpoints.CanSeePositions(Ctx()));
        Assert.False(ChatEndpoints.CanSeePositions(new DefaultHttpContext()));       // anonymous
    }

    [Fact]
    public void Every_room_endpoint_hands_the_caller_check_to_the_service_and_no_other_chat_DTO_carries_a_title()
    {
        var root = RepoRoot();
        var src = File.ReadAllText(Path.Combine(root, "src", "IPop.Api", "Endpoints", "ChatEndpoints.cs"));
        // Each call that builds a ChatRoomDto must pass the caller's admin check (default would hide it from an Admin; a literal true would leak).
        foreach (var call in new[] { "svc.GetRoomAsync(", "svc.CreateDirectRoomAsync(", "svc.CreateGroupRoomAsync(", "svc.FindExistingDmAsync(" })
            foreach (var idx in AllIndexes(src, call))
            {
                var end = src.IndexOf(';', idx);
                Assert.Contains("CanSeePositions(http)", src[idx..end]);
            }
        Assert.DoesNotContain("includePosition: true", src);

        // memberChanged / roomUpdated / mentions / list rows ride the hub or REST to non-admins: none may have a title property.
        foreach (var t in new[] { typeof(MemberChangeDto), typeof(RoomUpdateDto), typeof(MentionUserDto), typeof(RoomListDto), typeof(ChatRoomDto), typeof(MessageDto), typeof(SeenByDto) })
            Assert.DoesNotContain(t.GetProperties(), p => p.Name.Contains("Position", StringComparison.OrdinalIgnoreCase));
        Assert.Single(typeof(MemberDto).GetProperties().Where(p => p.Name.Contains("Position", StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData("Asst. Manager 1", "ICT", "Asst. Manager 1 · ICT")]
    [InlineData(null, "ICT", "ICT")]
    [InlineData("  ", "ICT", "ICT")]
    [InlineData("Asst. Manager 1", null, "Asst. Manager 1")]
    [InlineData("Asst. Manager 1", "", "Asst. Manager 1")]
    [InlineData(null, null, null)]
    [InlineData("", "  ", null)]
    [InlineData("  Lead  ", " ICT ", "Lead · ICT")]
    public void Compose_shows_what_exists_and_nothing_when_nothing_exists(string? position, string? department, string? expected)
        => Assert.Equal(expected, ChatJobLine.Compose(position, department));

    [Fact]
    public void Of_a_member_without_a_title_or_department_has_no_line()
    {
        Assert.Null(ChatJobLine.Of(null));
        Assert.Null(ChatJobLine.Of(new MemberDto(Guid.NewGuid(), "1", "A", "member", "on")));
        Assert.Equal("ICT", ChatJobLine.Of(new MemberDto(Guid.NewGuid(), "1", "A", "member", "on", Department: "ICT")));
    }

    private static IEnumerable<int> AllIndexes(string s, string what)
    {
        for (var i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + 1, StringComparison.Ordinal)) yield return i;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPop.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
