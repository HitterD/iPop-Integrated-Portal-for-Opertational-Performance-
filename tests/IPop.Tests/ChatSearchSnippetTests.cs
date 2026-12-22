using System.Reflection;
using IPop.Application.Chat;
using IPop.Application.Search;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Search.Providers;
using Xunit;

namespace IPop.Tests;

/// The global search (Ctrl+K) snippet for a poll or a note card. The REAL ChatSearchProvider over the REAL ChatService data: the hit's snippet is the
/// summary line ("Poll: <question>" / "Note: <title>"), never the card's JSON, a voter list or a NIK. The only stand-in is the message SEARCH itself
/// (ILike is Npgsql-only, as in GlobalSearchTests): it reads the room through the real service and keeps the messages whose stored text contains the query.
public class ChatSearchSnippetTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Nik = "VOTER-NIK-7741";

    public class SqliteSearch : DispatchProxy
    {
        public ChatService Real = null!; public Guid Room; public Func<Dictionary<Guid, string>> Stored = null!;
        protected override object? Invoke(MethodInfo? m, object?[]? a)
        {
            if (m!.Name == nameof(IChatService.SearchAllMessagesAsync))
            {
                var userId = (Guid)a![0]!; var query = (string)a[1]!;
                return Task.Run(async () =>
                {
                    var all = await Real.GetMessagesAsync(Room, userId, 1, 100, Ct);
                    // ILike runs on the STORED text (voters included), which is exactly why the snippet must not echo it.
                    var stored = Stored();
                    var hits = all.Items.Where(x => stored[x.Id].Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
                    return new PagedResult<MessageDto>(hits, hits.Count, 1, 20);
                });
            }
            if (m.Name == nameof(IChatService.SearchRoomsAsync)) return Task.FromResult(new PagedResult<RoomListDto>([], 0, 1, 20));
            return m.Invoke(Real, a);
        }
    }

    private static string Poll(string question) =>
        "[poll]" + System.Text.Json.JsonSerializer.Serialize(new { Question = question, Options = new[] { "Rice", "Noodles" }, AllowMultiple = false,
            Votes = new Dictionary<string, string[]> { ["0"] = [Nik, "VOTER-NIK-9902"], ["1"] = ["VOTER-NIK-1103"] } });

    private static async Task<SearchHit> OneHit(string content, string query)
    {
        using var t = new TestDb();
        var a = t.AddUser("S_A"); a.Name = "Ana"; var b = t.AddUser("S_B"); b.Name = "Bea"; t.Db.SaveChanges();
        var room = t.AddRoom("group", "Line 2"); t.AddMember(room.Id, a.Id); t.AddMember(room.Id, b.Id);
        t.AddMessage(room.Id, b.Id, content.Replace("{BEA}", b.Id.ToString("D")));
        var proxy = DispatchProxy.Create<IChatService, SqliteSearch>();
        var impl = (SqliteSearch)(object)proxy; impl.Real = new ChatService(t.Verify()); impl.Room = room.Id; impl.Stored = () => t.Verify().ChatMessages.ToDictionary(x => x.Id, x => x.Content);
        var page = await new ChatSearchProvider(proxy).SearchAsync(new SearchQuery(a.Id, query, 1, 10), Ct);
        return Assert.Single(page.Items.Where(i => i.Id.StartsWith("msg:")));
    }

    [Fact]
    public async Task A_meeting_link_is_shown_without_its_passcode()
    {
        var hit = await OneHit("Weekly sync https://ipop.santos.co.id/calls/j/482193706#p=483920 see you", "weekly");
        Assert.Equal("Weekly sync https://ipop.santos.co.id/calls/j/482193706 see you", hit.Snippet);
    }

    [Fact]
    public async Task A_note_card_is_found_by_its_text_and_shown_as_Note_and_its_title()
    {
        var card = "[note]" + System.Text.Json.JsonSerializer.Serialize(new { id = Guid.NewGuid(), title = "Q4 plan for @[Bea](u:{BEA})", emoji = "📝", accent = "blue", level = "edit", excerpt = "budget secrets VOTER-NIK-7741" },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var hit = await OneHit(card.Replace("\\u0022", "\""), "budget");
        Assert.Equal("Note: Q4 plan for @Bea", hit.Snippet);
        Assert.DoesNotContain("{", hit.Snippet); Assert.DoesNotContain("excerpt", hit.Snippet); Assert.DoesNotContain("VOTER", hit.Snippet);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[forwarded] ")]
    public async Task A_poll_also_the_old_forwarded_kind_is_shown_as_Poll_and_its_question_without_voters(string prefix)
    {
        var hit = await OneHit(prefix + Poll("Lunch with @[Bea](u:{BEA}) today?"), "lunch");
        Assert.Equal("Poll: Lunch with @Bea today?", hit.Snippet);
        Assert.DoesNotContain("VOTER", hit.Snippet); Assert.DoesNotContain("{", hit.Snippet);
        Assert.StartsWith("/chat/", hit.Url);
    }

    [Fact]
    public async Task A_poll_found_only_by_a_voters_NIK_never_shows_the_NIK()
    {
        // The stored text matches (that is the ILike seam; the real search excludes polls with votes, see ChatSearchPrivacy), the snippet still must not echo it.
        var hit = await OneHit(Poll("Lunch?"), "7741");
        Assert.Equal("Poll: Lunch?", hit.Snippet);
    }

    [Fact]
    public async Task Ordinary_text_keeps_its_snippet_around_the_match_as_before()
    {
        var hit = await OneHit("please check the budget numbers before Friday", "budget");
        Assert.Contains("budget", hit.Snippet);
        Assert.Contains("check the", hit.Snippet);
        var forwarded = await OneHit("[forwarded] the invoice is ready", "invoice");
        Assert.DoesNotContain("[forwarded]", forwarded.Snippet);
    }
}
