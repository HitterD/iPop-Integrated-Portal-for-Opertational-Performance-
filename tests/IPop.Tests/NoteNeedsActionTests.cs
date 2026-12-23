using IPop.Application.Notes;
using IPop.Application.Notifications;
using IPop.Core.Entities;
using IPop.Infrastructure.Notes;
using IPop.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using World = IPop.Tests.NoteNotificationCleanupTests.World;

namespace IPop.Tests;

/// Needs action of Notes (notification contract section 4): a mention waits until the person opens the note or replies, and
/// nobody is asked about a comment, a page or an access that is gone.
public sealed class NoteNeedsActionTests
{
    private const string Text = NoteNotificationCleanupTests.Secret;

    private sealed class Recorder(bool fails = false) : INotificationNeeds
    {
        public List<(Guid User, string Key, string Needs, CancellationToken Token)> Calls { get; } = [];
        public Task ResolveAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, CancellationToken ct)
        {
            foreach (var u in userIds) Calls.Add((u, targetKey, needs, ct));
            return fails ? throw new InvalidOperationException(Text) : Task.CompletedTask;
        }
        public Task RequireAsync(IReadOnlyCollection<Guid> userIds, string targetKey, string needs, DateTime? until, CancellationToken ct) => Task.CompletedTask;
    }

    /// Notifications about this page that wait for this person, as the Needs action view counts them.
    private static int Waiting(World w, User u, Guid page) => w.T.Verify().NotificationDeliveries
        .Where(d => d.UserId == u.Id && d.Request.TargetUrl == $"/notes/{page}").Count(NotificationViews.NeedsOpen(DateTime.UtcNow));

    private static Task MentionOnPage(World w, Guid page, params User[] to) =>
        w.Send(w.Maya, HttpMethod.Post, $"/{page}/mentions", new { userIds = to.Select(u => u.Id), context = Text });

    private static async Task<Guid> SharedPage(World w, string title = "Plan")
    {
        var page = await w.Page(title);
        await w.Share(page, w.Rina); await w.Share(page, w.Budi);
        return page;
    }

    [Fact]
    public async Task Opening_the_note_ends_its_mentions_for_that_person_only()
    {
        await using var w = await World.StartAsync();
        var page = await SharedPage(w); var other = await SharedPage(w, "Other");
        foreach (var p in new[] { page, other }) await w.Comment(p, Text, w.Rina, w.Budi);
        await MentionOnPage(w, page, w.Rina);
        Assert.Equal(2, Waiting(w, w.Rina, page));

        await w.Send(w.Rina, HttpMethod.Get, $"/{page}");

        Assert.Equal(0, Waiting(w, w.Rina, page));
        Assert.Equal(1, Waiting(w, w.Rina, other));
        Assert.Equal(1, Waiting(w, w.Budi, page));
    }

    [Fact]
    public async Task Replying_without_opening_the_note_ends_the_mention_and_reading_its_comments_does_not()
    {
        await using var w = await World.StartAsync();
        var page = await SharedPage(w);
        var (thread, _) = await w.Comment(page, Text, w.Rina, w.Budi);

        await w.Send(w.Rina, HttpMethod.Get, $"/{page}/threads");                  // what the Notifier's preview loads
        Assert.Equal(1, Waiting(w, w.Rina, page));
        await w.Send(w.Rina, HttpMethod.Post, $"/{page}/threads/{thread}/replies", new NoteReplyRequest("ok", null));

        Assert.Equal(0, Waiting(w, w.Rina, page));
        Assert.Equal(1, Waiting(w, w.Budi, page));
    }

    [Fact]
    public async Task A_mention_after_the_note_was_opened_waits_again()
    {
        await using var w = await World.StartAsync();
        var page = await SharedPage(w);
        await w.Comment(page, Text, w.Rina);
        await w.Send(w.Rina, HttpMethod.Get, $"/{page}");

        await w.Comment(page, Text, w.Rina);

        Assert.Equal(1, Waiting(w, w.Rina, page));
    }

    [Fact]
    public async Task A_deleted_comment_leaves_and_another_mention_in_the_same_note_stays()
    {
        await using var w = await World.StartAsync();
        var page = await SharedPage(w);
        var (_, gone) = await w.Comment(page, Text, w.Rina);
        await w.Comment(page, "another", w.Rina);

        await w.Send(w.Maya, HttpMethod.Delete, $"/{page}/comments/{gone}");

        Assert.Equal(1, Waiting(w, w.Rina, page));
    }

    [Fact]
    public async Task A_note_in_Trash_asks_nobody_any_more_and_a_restore_does_not_ask_again()
    {
        await using var w = await World.StartAsync();
        var root = await SharedPage(w); var child = await w.Page("Child", root); var kept = await SharedPage(w, "Kept");
        foreach (var p in new[] { root, child, kept }) { await w.Comment(p, Text, w.Rina); await MentionOnPage(w, p, w.Rina, w.Budi); }

        await w.Send(w.Maya, HttpMethod.Delete, $"/{root}");

        void Closed() { foreach (var u in new[] { w.Rina, w.Budi }) foreach (var p in new[] { root, child }) Assert.Equal(0, Waiting(w, u, p)); }
        Closed();
        Assert.Equal((2, 1), (Waiting(w, w.Rina, kept), Waiting(w, w.Budi, kept)));
        Assert.Equal([Text, Text], w.Texts(w.Rina, child));                        // still in the list, with its text

        await w.Send(w.Maya, HttpMethod.Post, $"/{root}/restore");
        Closed();
        await w.Comment(child, "new", w.Rina);                                     // access was never taken away
        Assert.Equal(1, Waiting(w, w.Rina, child));
    }

    /// Published at the same moment as the note went to Trash: the re-check after publishing closes it.
    [Fact]
    public async Task A_mention_that_lands_just_after_the_note_went_to_Trash_does_not_wait()
    {
        await using var w = await World.StartAsync();
        var root = await SharedPage(w); var child = await w.Page("Child", root);
        await w.Send(w.Maya, HttpMethod.Delete, $"/{root}");
        await NoteNotificationCleanupTests.Gateway(w.T.Verify()).PublishInternalAsync("notes", "note.mention", "T", Text, new NotificationTarget(UserId: w.Rina.Id),
            actorUserId: null, idempotencyKey: "late", targetUrl: $"/notes/{child}");
        Assert.Equal(1, Waiting(w, w.Rina, child));

        await WithNeeds(w).RecheckNotificationsAsync(child, [w.Rina.Id], null, default);

        Assert.Equal(0, Waiting(w, w.Rina, child));
        Assert.Equal([Text], w.Texts(w.Rina, child));
    }

    private static NoteService WithNeeds(World w)
    {
        var db = w.T.Verify();
        return new NoteService(db, needs: new NotificationNeeds(db, NullLogger<NotificationNeeds>.Instance));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("expired")]
    public async Task A_note_deleted_for_good_asks_nobody_any_more_also_about_its_sub_notes(string how)
    {
        await using var w = await World.StartAsync();
        var root = await SharedPage(w); var child = await w.Page("Child", root); var kept = await SharedPage(w, "Kept");
        foreach (var p in new[] { root, child, kept }) { await w.Comment(p, Text, w.Rina); await MentionOnPage(w, p, w.Rina, w.Budi); }
        await w.Notes.TrashAsync(w.Maya.Id, root, default);                        // trashed before Trash closed mentions
        Assert.Equal(2, Waiting(w, w.Rina, child));

        if (how == "owner") await w.Send(w.Maya, HttpMethod.Delete, $"/{root}/purge");
        else await WithNeeds(w).PurgeExpiredTrashAsync(TimeSpan.FromSeconds(-5), 10, default);

        Assert.False(w.T.Verify().NotePages.Any(p => p.Id == root || p.Id == child));
        foreach (var u in new[] { w.Rina, w.Budi }) foreach (var p in new[] { root, child }) Assert.Equal(0, Waiting(w, u, p));
        var links = new[] { $"/notes/{root}", $"/notes/{child}" };
        var closed = w.T.Verify().NotificationDeliveries.Where(d => links.Contains(d.Request.TargetUrl!) && d.Needs != null).Select(d => d.NeedsResolvedAt).ToList();
        Assert.Equal(6, closed.Count);                                             // per note: Rina's comment and page mention, Budi's page mention
        Assert.DoesNotContain(null, closed);                                       // really closed, not just hidden from the view
        Assert.Equal(2, Waiting(w, w.Rina, kept));
        Assert.Equal(1, Waiting(w, w.Budi, kept));
    }

    /// Mentions typed into the page as well as comments: every way of losing the page.
    [Theory]
    [InlineData("share")]
    [InlineData("move")]
    [InlineData("restore")]
    [InlineData("purge")]
    [InlineData("left")]
    [InlineData("removed")]
    [InlineData("deleted")]
    [InlineData("project")]
    public async Task Whoever_loses_the_note_is_not_asked_any_more_and_the_others_still_are(string how)
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook");
        var share = how is "left" or "removed" or "deleted" or "project" ? await w.Share(root, room: w.Line2) : await w.Share(root, w.Rina);
        var page = await w.Page("Salaries", root, how == "purge" ? await Editor(w, root) : null);
        if (how != "purge") await w.Share(page, w.Budi);
        await w.Comment(page, Text, w.Rina, w.Budi); await MentionOnPage(w, page, w.Rina, w.Budi);
        Assert.Equal((2, 2), (Waiting(w, w.Rina, page), Waiting(w, w.Budi, page)));

        switch (how)
        {
            case "share": await w.Unshare(root, share); break;
            case "move": await w.Send(w.Maya, HttpMethod.Post, $"/{page}/move", new MoveNoteRequest(null, null, true)); break;
            case "restore":
                await w.Send(w.Maya, HttpMethod.Delete, $"/{page}"); await w.Send(w.Maya, HttpMethod.Delete, $"/{root}");
                await w.Send(w.Maya, HttpMethod.Post, $"/{page}/restore"); break;
            case "purge": await w.Send(w.Maya, HttpMethod.Delete, $"/{root}"); await w.Send(w.Maya, HttpMethod.Delete, $"/{root}/purge"); break;
            default: await NoteNotificationCleanupTests.OutOfRoom(w.T.Verify(), w, how); break;
        }

        // These two go through Trash, which closes the mentions for everyone.
        Assert.Equal((0, how is "restore" or "purge" ? 0 : 2), (Waiting(w, w.Rina, page), Waiting(w, w.Budi, page)));
    }

    /// Budi may add sub-notes to Maya's page, so one of them is Budi's own.
    private static async Task<User> Editor(World w, Guid root) { await w.Share(root, w.Budi); return w.Budi; }

    /// Each way of closing a mention by itself. The mention is typed into the page: deleting a comment closes its own mentions
    /// through "Message deleted", so only a page mention shows that a purge asks for it too.
    [Theory]
    [InlineData("open", false)]
    [InlineData("open", true)]
    [InlineData("reply", false)]
    [InlineData("reply", true)]
    [InlineData("trash", false)]
    [InlineData("trash", true)]
    [InlineData("purge", false)]
    [InlineData("purge", true)]
    public async Task Resolves_after_the_change_without_the_request_token_and_a_failure_is_only_logged(string how, bool fails)
    {
        await using var w = await World.StartAsync();
        var page = await SharedPage(w); var (thread, _) = await w.Comment(page, "no mention");
        await MentionOnPage(w, page, w.Rina);
        if (how == "purge") await w.Notes.TrashAsync(w.Maya.Id, page, default);    // without Needs, so the mention still waits
        Assert.Equal(1, Waiting(w, w.Rina, page));
        using var logs = new ChatLogCapture();
        using var factory = new LoggerFactory([logs]);
        using var request = new CancellationTokenSource();
        var needs = new Recorder(fails);
        var notes = new NoteService(w.T.Verify(), factory.CreateLogger<NoteService>(), needs);

        Assert.True(how switch
        {
            "open" => (await notes.GetPageAsync(w.Rina.Id, page, request.Token)).Success,
            "reply" => (await notes.ReplyAsync(w.Rina.Id, page, thread, new NoteReplyRequest("ok", null), request.Token)).Success,
            "trash" => (await notes.TrashAsync(w.Maya.Id, page, request.Token)).Success,
            _ => (await notes.PurgeAsync(w.Maya.Id, page, request.Token)).Success,
        });

        Assert.Equal((w.Rina.Id, NotificationTargetKey.For("note", page), NotificationNeed.Reply, CancellationToken.None), Assert.Single(needs.Calls));
        var after = w.T.Verify();                                                  // the change itself is saved, also when closing fails
        Assert.True(how switch
        {
            "open" => after.NoteVisits.Any(v => v.PageId == page && v.UserId == w.Rina.Id),
            "reply" => after.NoteComments.Any(c => c.ThreadId == thread && c.AuthorId == w.Rina.Id),
            "trash" => after.NotePages.Any(p => p.Id == page && p.DeletedAt != null),
            _ => !after.NotePages.Any(p => p.Id == page),
        });
        Assert.Equal(fails ? 1 : 0, logs.Lines.Count(l => l.Text.Contains("Needs action")));
        Assert.DoesNotContain(logs.Lines, l => l.Text.Contains(Text));
    }

    [Fact]
    public async Task Nothing_is_resolved_when_the_note_cannot_be_opened_or_the_reply_is_refused()
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Private"); var (thread, _) = await w.Comment(page, Text);
        var needs = new Recorder();

        Assert.False((await new NoteService(w.T.Verify(), needs: needs).GetPageAsync(w.Rina.Id, page, default)).Success);
        Assert.False((await new NoteService(w.T.Verify(), needs: needs).ReplyAsync(w.Rina.Id, page, thread, new NoteReplyRequest("ok", null), default)).Success);
        Assert.False((await new NoteService(w.T.Verify(), needs: needs).ReplyAsync(w.Maya.Id, page, thread, new NoteReplyRequest(" ", null), default)).Success);

        Assert.Empty(needs.Calls);
    }
}
