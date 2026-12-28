using System.Data;
using System.Data.Common;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace IPop.Tests;

/// Chat search finds %, _ and \ as typed. ILike without an escape character is sent as ESCAPE '', which makes the \ we put
/// before them ordinary text. The searches themselves need Postgres: set IPOP_TEST_PG (see TestDb) to run them, they are skipped
/// without it. The last two tests read only the SQL that would be sent, so they guard this in CI too.
public class ChatSearchLikeEscapeTests(ITestOutputHelper output)
{
    private bool NoPostgres()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IPOP_TEST_PG"))) return false;
        output.WriteLine("SKIPPED: IPOP_TEST_PG is not set.");
        return true;
    }

    // Each search text with a text that must be found and one that only a wildcard (or a lost \) would find.
    public static TheoryData<string, string, string> Texts => new()
    {
        { "50%", "diskon 50% hari ini", "ada 500 orang" },
        { "5%0", "kode 5%0 dipakai", "kode 5120 dipakai" },
        { "%%", "hasil 100%% benar", "hasil 100% benar" },
        { "file_name", "lihat file_name ya", "lihat fileXname ya" },
        { "__", "nama a__b", "nama ab" },
        { @"C:\data", @"simpan di C:\data saja", "simpan di C:data saja" },
        { @"\\nas", @"buka \\nas\umum", @"buka \nas\umum" },
        { @"a\%b", @"pola a\%b", "pola a%b" },
        { "laporan", "ini LAPORAN bulanan", "ini lapor bulanan" },
        { "  laporan ", "ini laporan bulanan", "ini lapor bulanan" },
    };

    [Theory, MemberData(nameof(Texts))]
    public async Task Messages_are_found_as_typed(string q, string hit, string miss)
    {
        if (NoPostgres()) return;
        using var t = new TestDb();
        var (me, other) = (t.AddUser("LA"), t.AddUser("LB"));
        var room = t.AddRoom("group", "G");
        t.AddMember(room.Id, me.Id); t.AddMember(room.Id, other.Id);
        var found = t.AddMessage(room.Id, other.Id, hit);
        t.AddMessage(room.Id, other.Id, miss);
        // The same text where it must stay hidden: a room I left, and the voter list of a poll.
        var left = t.AddRoom("group", "Left");
        t.AddMember(left.Id, me.Id, leftAt: DateTime.UtcNow); t.AddMember(left.Id, other.Id);
        t.AddMessage(left.Id, other.Id, hit);
        t.AddMessage(room.Id, other.Id, "[poll]{\"Question\":\"" + hit + "\",\"Votes\":{\"x\":[0]}}");
        IChatService s = t.NewChatService();

        var inRoom = await s.SearchMessagesAsync(me.Id, room.Id, q, 1, 20, default);
        var everywhere = await s.SearchAllMessagesAsync(me.Id, q, 1, 20, default);

        Assert.Equal((found.Id, 1), (Assert.Single(inRoom.Items).Id, inRoom.TotalCount));
        Assert.Equal((found.Id, 1), (Assert.Single(everywhere.Items).Id, everywhere.TotalCount));
        Assert.Empty((await s.SearchMessagesAsync(me.Id, left.Id, q, 1, 20, default)).Items);
    }

    [Theory, MemberData(nameof(Texts))]
    public async Task Rooms_are_found_as_typed_by_name_and_by_member(string q, string hit, string miss)
    {
        if (NoPostgres()) return;
        using var t = new TestDb();
        var (me, hitUser, missUser) = (t.AddUser("LA"), t.AddUser("LB"), t.AddUser("LC"));
        hitUser.Name = hit; missUser.Name = miss;
        t.Db.SaveChanges();
        var byName = t.AddRoom("group", hit);
        var notByName = t.AddRoom("group", miss);
        var byMember = t.AddRoom(); var notByMember = t.AddRoom();
        foreach (var r in new[] { byName, notByName, byMember, notByMember }) t.AddMember(r.Id, me.Id);
        t.AddMember(byMember.Id, hitUser.Id); t.AddMember(notByMember.Id, missUser.Id);
        IChatService s = t.NewChatService();

        var rooms = await s.SearchRoomsAsync(me.Id, q, default);

        Assert.Equal(new[] { byName.Id, byMember.Id }.Order(), rooms.Items.Select(r => r.Id).Order());
    }

    [Theory, MemberData(nameof(Texts))]
    public async Task People_are_found_as_typed_by_name_and_by_email(string q, string hit, string miss)
    {
        if (NoPostgres()) return;
        using var t = new TestDb();
        var users = new[] { t.AddUser("LA"), t.AddUser("LB"), t.AddUser("LC"), t.AddUser("LD") };
        users[0].Name = hit; users[1].Name = miss; users[2].Email = hit; users[3].Email = miss;
        t.Db.SaveChanges();

        var found = await ChatUserEndpoints.MatchNameOrEmail(t.Db.Users.AsNoTracking(), q).Select(u => u.Id).ToListAsync();

        Assert.Equal(new[] { users[0].Id, users[2].Id }.Order(), found.Order());
    }

    // ── Without a database: the SQL that would be sent ──

    [Theory]
    [InlineData("room", 1)]
    [InlineData("everywhere", 1)]
    [InlineData("rooms", 2)]
    public async Task The_search_names_its_escape_character(string how, int likes)
    {
        var sent = new NotSent();
        using var db = new IPopDbContext(Offline().AddInterceptors(sent, new NoConnection()).Options);
        IChatService s = new ChatService(db);
        await Assert.ThrowsAnyAsync<Exception>(() => how switch
        {
            "room" => s.SearchMessagesAsync(Guid.NewGuid(), Guid.NewGuid(), "50%", 1, 20, default),
            "everywhere" => s.SearchAllMessagesAsync(Guid.NewGuid(), "50%", 1, 20, default),
            _ => (Task)s.SearchRoomsAsync(Guid.NewGuid(), "50%", default),
        });
        AssertEscaped(Assert.Single(sent.Sql, x => x.Contains("ILIKE")), likes);
    }

    [Fact]
    public void The_people_search_names_its_escape_character()
    {
        using var db = new IPopDbContext(Offline().Options);
        AssertEscaped(ChatUserEndpoints.MatchNameOrEmail(db.Users, "50%").ToQueryString(), 2);
    }

    private static void AssertEscaped(string sql, int likes)
    {
        Assert.Equal(likes, sql.Split(" ILIKE ").Length - 1);
        Assert.Equal(likes, sql.Split(@" ESCAPE '\'").Length - 1);
    }

    private static DbContextOptionsBuilder<IPopDbContext> Offline() => new DbContextOptionsBuilder<IPopDbContext>().UseNpgsql("Host=unused.invalid");

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection c, ConnectionEventData d, InterceptionResult r, CancellationToken ct = default)
            => new(InterceptionResult.Suppress());
    }

    /// Keeps the SQL and answers every query with one row holding true: "yes, a member" for the check before a room search. The
    /// count after it cannot read that and throws, which is far enough.
    private sealed class NotSent : DbCommandInterceptor
    {
        public readonly List<string> Sql = [];
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData d, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        {
            Sql.Add(c.CommandText);
            var yes = new DataTable { Columns = { { "x", typeof(bool) } }, Rows = { true } };
            return new(InterceptionResult<DbDataReader>.SuppressWithResult(yes.CreateDataReader()));
        }
    }
}
