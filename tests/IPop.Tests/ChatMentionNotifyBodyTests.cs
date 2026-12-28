using IPop.Application.Chat;
using IPop.Application.Chat.Mentions;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// What the "@you" toast says for a poll or a note card. The REAL ChatMentionNotifyWorker and the REAL NotificationGateway over SQLite: the body that is
/// stored (and pushed to the Windows toast) for a chat.mention is a short readable line, never the card's JSON, a voter list or a NIK.
public class ChatMentionNotifyBodyTests
{
    private sealed class NoBroadcast : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private const string VoterNik = "VOTER-NIK-7741";

    private static string Poll(string question) =>
        "[poll]" + System.Text.Json.JsonSerializer.Serialize(new { Question = question, Options = new[] { "Rice", "Noodles" }, AllowMultiple = false,
            Votes = new Dictionary<string, string[]> { ["0"] = [VoterNik, "VOTER-NIK-9902"], ["1"] = ["VOTER-NIK-1103"] } });

    /// Sends one message that mentions Bea (a ChatMentions row, as SendMessage writes it) and lets the worker notify her. Returns the stored chat.mention body.
    private static async Task<string> BodyFor(string content, Action<TestDb, User>? more = null)
    {
        using var t = new TestDb();
        var sender = t.AddUser("SENDER-1"); sender.Name = "Sam Sender";
        var bea = t.AddUser("BEA-1"); bea.Name = "Bea";
        t.Db.SaveChanges();
        var room = t.AddRoom("group", "Line 2"); t.AddMember(room.Id, sender.Id); t.AddMember(room.Id, bea.Id);
        var msg = t.AddMessage(room.Id, sender.Id, content.Replace("{BEA}", bea.Id.ToString("D")));
        t.Db.ChatMentions.Add(new ChatMention { Id = Guid.NewGuid(), MessageId = msg.Id, UserId = bea.Id, CreatedAt = DateTime.UtcNow });
        t.Db.SaveChanges();
        more?.Invoke(t, bea);

        // TestDb is ONE SQLite connection and EF re-registers its SQLite functions on it for every new DbContext, which SQLite refuses
        // (error 5) while another statement is active on the connection. So while the worker runs, this thread must not touch the
        // database at all: it waits for the worker's own final save instead of polling with a second context.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var ctx = new IPopDbContext(t.Options);
            // The gateway saves on this same scoped context first (mention still un-notified); the worker's last save marks it notified.
            ctx.SavedChanges += (_, _) =>
            {
                if (ctx.ChangeTracker.Entries<ChatMention>().Any(e => e.Entity.NotifiedAt != null)) done.TrySetResult();
            };
            return ctx;
        });
        services.AddScoped<INotificationGateway>(sp => new NotificationGateway(NullLogger<NotificationGateway>.Instance, sp.GetRequiredService<IPopDbContext>(), new NoBroadcast()));
        await using var provider = services.BuildServiceProvider();
        var worker = new ChatMentionNotifyWorker(provider.GetRequiredService<IServiceScopeFactory>());
        await worker.StartAsync(default);
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { await worker.StopAsync(default); }   // returns once the loop has exited, so the reads below have the connection to themselves

        var db = t.Verify();
        Assert.NotNull(db.ChatMentions.Single().NotifiedAt);
        return db.NotificationRequests.Single(r => r.EventType == "chat.mention").Body;
    }

    [Fact]
    public async Task A_poll_whose_question_mentions_somebody_notifies_with_Poll_and_the_question_never_the_JSON()
    {
        var body = await BodyFor(Poll("Lunch, @[Bea](u:{BEA}) - rice or noodles?"));
        Assert.Equal("Poll: Lunch, @Bea - rice or noodles?", body);
        Assert.DoesNotContain("{", body); Assert.DoesNotContain("Votes", body); Assert.DoesNotContain("VOTER", body); Assert.DoesNotContain(VoterNik, body);
    }

    [Fact]
    public async Task A_poll_forwarded_with_the_old_prefix_is_still_a_poll()
    {
        var body = await BodyFor("[forwarded] " + Poll("Rice @[Bea](u:{BEA})?"));
        Assert.Equal("Poll: Rice @Bea?", body);
    }

    [Fact]
    public async Task A_long_question_is_cut_with_an_ellipsis_and_blanks_are_collapsed()
    {
        var body = await BodyFor(Poll("@[Bea](u:{BEA}) " + string.Join("   ", Enumerable.Repeat("which", 60))));
        Assert.True(body.Length <= 120, body.Length.ToString());
        Assert.StartsWith("Poll: @Bea which which", body);
        Assert.EndsWith("…", body);
        Assert.DoesNotContain("  ", body);
    }

    [Fact]
    public async Task A_poll_with_no_readable_question_is_just_Poll()
    {
        Assert.Equal("Poll", await BodyFor("[poll]{not json @[Bea](u:{BEA})"));
        Assert.Equal("Poll", await BodyFor("""[poll]{"Options":["a","b"],"Votes":{"0":["VOTER-NIK-7741"]}} @[Bea](u:{BEA})"""));
    }

    [Fact]
    public async Task A_note_card_notifies_with_its_title_not_its_JSON()
    {
        var card = "[note]" + System.Text.Json.JsonSerializer.Serialize(new { id = Guid.NewGuid(), title = "Q4 plan for @[Bea](u:{BEA})", emoji = "📝", accent = "blue", level = "edit", excerpt = "secret excerpt VOTER-NIK-7741" },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var body = await BodyFor(card.Replace("\\u0022", "\""));
        Assert.StartsWith("Note: Q4 plan for", body);
        Assert.DoesNotContain("{", body); Assert.DoesNotContain("excerpt", body); Assert.DoesNotContain("VOTER", body);
        Assert.Equal("Note", await BodyFor("[note]{broken @[Bea](u:{BEA})"));
    }

    [Fact]
    public async Task Plain_text_is_unchanged_mentions_are_flattened_as_before()
    {
        Assert.Equal("@Bea please check the numbers", await BodyFor("@[Bea](u:{BEA}) please check the numbers"));
        var cut = await BodyFor("@[Bea](u:{BEA}) " + new string('x', 300));
        Assert.Equal(120, cut.Length);                                   // the same hard cut MentionPlainText.Project(…, 120) always made
    }

    /// "Block contact" was removed: a row left in UserBlocks does not swallow the "@you" either.
    [Fact]
    public async Task A_mention_from_somebody_blocked_long_ago_still_notifies() =>
        Assert.Equal("@Bea please check", await BodyFor("@[Bea](u:{BEA}) please check", (t, bea) =>
        {
            t.Db.UserBlocks.Add(new UserBlock { UserId = bea.Id, BlockedUserId = t.Db.Users.Single(u => u.Nik == "SENDER-1").Id, CreatedAt = DateTime.UtcNow });
            t.Db.SaveChanges();
        }));

    [Fact]
    public void The_same_helper_gives_the_other_places_the_same_line_and_pins_never_show_a_note_card_raw()
    {
        Assert.Equal("Poll: Lunch?", ChatPreviewText.Notification(Poll("Lunch?")));
        Assert.Equal("", ChatPreviewText.Notification(""));
        // Pins, saved messages and banners go through MentionPlainText: a note card is "📄 Note" there, as in the room list.
        Assert.Equal("📄 Note", MentionPlainText.Project("[note]{\"title\":\"x\",\"excerpt\":\"VOTER-NIK-7741\"}", 120));
        Assert.Equal("📄 Note", MentionPlainText.Project("[note]{\"title\":\"x\"}"));
        Assert.Equal("📊 Poll", MentionPlainText.Project(Poll("Lunch?"), 120));
        Assert.Equal("[not a note] hi", MentionPlainText.Project("[not a note] hi", 120));
    }
}
