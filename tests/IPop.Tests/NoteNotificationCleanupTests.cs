using System.Data.Common;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Api.Notes;
using IPop.Application.Attachments;
using IPop.Application.Notes;
using IPop.Application.Notifications;
using IPop.Application.Projects;
using IPop.Core.Entities;
using IPop.Infrastructure.Chat;
using IPop.Infrastructure.Links;
using IPop.Infrastructure.Notes;
using IPop.Infrastructure.Notifications;
using IPop.Infrastructure.Persistence;
using IPop.Infrastructure.Projects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// Audit 2026-12-23, S1 + S2 for Notes, over the real endpoints, service and gateway: whoever loses a page loses its notifications,
/// everyone else keeps theirs, and a deleted comment leaves "Message deleted".
public class NoteNotificationCleanupTests
{
    internal const string Secret = "gaji Sari 12.500.000";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class NoBroadcast : INotificationRealtimeBroadcaster
    {
        public Task BroadcastAsync(IReadOnlyList<NotificationDeliveryState> deliveries, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Hasher : IPop.Application.Auth.IPasswordHasher
    {
        public string Hash(string password) => password;
        public bool Verify(string password, string hash) => false;
    }

    internal static NotificationGatewayService Gateway(IPopDbContext db) => new(db, new Hasher(), NullLogger<NotificationGatewayService>.Instance, new NoBroadcast());

    /// Maya owns the notes; Rina and Budi are colleagues, in the chat "Line 2" with her.
    internal sealed class World : IAsyncDisposable
    {
        private readonly ChatNikPrivacyWorld chat = new();
        private WebApplication app = null!;
        private HttpClient http = null!;
        public TestDb T => chat.T;
        public User Maya => chat.Me;
        public User Rina => chat.Ra;
        public User Budi => chat.Bu;
        public Guid Line2 => chat.Group.Id;
        public NoteService Notes => new(T.Verify());

        public static async Task<World> StartAsync(Action<WebApplicationBuilder>? more = null)
        {
            var w = new World();
            (w.app, w.http) = await w.chat.StartAsync(a => a.MapNotes(), b =>
            {
                b.Services.AddScoped<INoteService, NoteService>();
                b.Services.AddScoped<INotificationNeeds>(sp => new NotificationNeeds(sp.GetRequiredService<IPopDbContext>(), NullLogger<NotificationNeeds>.Instance));
                b.Services.AddScoped<INotificationGatewayService>(sp => Gateway(sp.GetRequiredService<IPopDbContext>()));
                b.Services.AddSingleton((IHubContext<NotesHub>)DispatchProxy.Create<IHubContext<NotesHub>, NotesHubRevocationTests.Rec>());
                b.Services.AddScoped<IProjectService>(_ => throw new NotSupportedException());
                b.Services.AddSingleton(DispatchProxy.Create<IAttachmentStore, NotesHubRevocationTests.Rec>());
                b.Services.AddScoped<SafeHttpFetcher>(_ => throw new NotSupportedException());
                b.Services.AddScoped<NoteFilePreviewService>(_ => throw new NotSupportedException());
                more?.Invoke(b);
            });
            return w;
        }

        public async Task<JsonElement> Send(User who, HttpMethod m, string path, object? body = null)
        {
            using var res = await http.SendAsync(ChatNikPrivacyWorld.Req(m, "/api/notes" + path, who.Nik, body: body));
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.IsSuccessStatusCode, $"{m} {path}: {res.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement;
        }

        public async Task<Guid> Page(string title, Guid? parent = null, User? owner = null) =>
            (await Send(owner ?? Maya, HttpMethod.Post, "", new CreateNoteRequest(parent, title, null, null, null, null))).GetProperty("id").GetGuid();

        public async Task<Guid> Share(Guid page, User? user = null, Guid? room = null) =>
            (await Send(Maya, HttpMethod.Post, $"/{page}/shares", new AddNoteShareRequest(user?.Id, room, NoteLevels.Edit))).GetProperty("id").GetGuid();

        public Task Unshare(Guid page, Guid share) => Send(Maya, HttpMethod.Delete, $"/{page}/shares/{share}");

        /// A comment that mentions these people. Returns (thread, comment).
        public async Task<(Guid Thread, Guid Comment)> Comment(Guid page, string text, params User[] to)
        {
            var t = await Send(Maya, HttpMethod.Post, $"/{page}/threads", new CreateNoteThreadRequest(null, null, text, to.Select(u => u.Id).ToList()));
            return (t.GetProperty("id").GetGuid(), t.GetProperty("comments")[0].GetProperty("id").GetGuid());
        }

        /// Comment texts in this person's inbox about this page.
        public List<string> Texts(User u, Guid page) => T.Verify().NotificationDeliveries
            .Where(d => d.UserId == u.Id && d.Request.TargetUrl == $"/notes/{page}" && d.Request.EventType != "note.shared")
            .Select(d => d.Request.Body).ToList().Order().ToList();

        public int All(User u, Guid page) => T.Verify().NotificationDeliveries.Count(d => d.UserId == u.Id && d.Request.TargetUrl == $"/notes/{page}");

        public async ValueTask DisposeAsync() { http.Dispose(); await app.DisposeAsync(); chat.Dispose(); }
    }

    [Fact]
    public async Task Removing_a_share_clears_the_page_and_its_sub_pages_for_that_person_only()
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook"); var child = await w.Page("Salaries", root); var other = await w.Page("Elsewhere");
        var rina = await w.Share(root, w.Rina); await w.Share(root, w.Budi); await w.Share(other, w.Rina);
        foreach (var p in new[] { root, child, other }) await w.Comment(p, Secret, w.Rina, w.Budi);
        Assert.Equal(2, w.All(w.Rina, root));                                    // shared + mentioned
        Assert.Equal([Secret], w.Texts(w.Rina, child));

        await w.Unshare(root, rina);

        Assert.Equal(0, w.All(w.Rina, root));
        Assert.Equal(0, w.All(w.Rina, child));
        Assert.Equal([Secret], w.Texts(w.Rina, other));
        Assert.Equal(2, w.All(w.Budi, root));
        Assert.Equal([Secret], w.Texts(w.Budi, child));
        Assert.Equal(3, w.T.Verify().PushJobs.Count(j => j.Kind == "close"));    // toasts of the three removed ones
    }

    [Theory]
    [InlineData("own share")]
    [InlineData("chat room")]
    [InlineData("parent")]
    [InlineData("owner")]
    public async Task Another_way_in_keeps_the_notifications_of_that_page(string way)
    {
        await using var w = await World.StartAsync();
        var top = await w.Page("Top"); var root = await w.Page("Handbook", top);
        var share = await w.Share(root, w.Rina);
        var child = await w.Page("Chapter", root, way == "owner" ? w.Rina : w.Maya);
        if (way == "own share") await w.Share(child, w.Rina);
        if (way == "chat room") await w.Share(child, room: w.Line2);
        if (way == "parent") await w.Share(top, w.Rina);
        await w.Comment(root, "on root", w.Rina); await w.Comment(child, "on child", w.Rina);

        await w.Unshare(root, share);

        Assert.Equal(["on child"], w.Texts(w.Rina, child));
        Assert.Equal(way == "parent" ? ["on root"] : [], w.Texts(w.Rina, root));
    }

    [Fact]
    public async Task Removing_a_room_share_clears_its_members_except_who_has_a_share_of_their_own()
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Plan");
        var room = await w.Share(page, room: w.Line2); await w.Share(page, w.Budi);
        await w.Comment(page, Secret, w.Rina, w.Budi);

        await w.Unshare(page, room);

        Assert.Empty(w.Texts(w.Rina, page));
        Assert.Equal([Secret], w.Texts(w.Budi, page));
    }

    [Fact]
    public async Task Moving_a_page_out_of_a_shared_parent_clears_those_who_only_saw_it_through_the_parent()
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook"); var child = await w.Page("Salaries", root); var below = await w.Page("2026", child);
        await w.Share(root, w.Rina); await w.Share(root, w.Budi); await w.Share(child, w.Budi);
        foreach (var p in new[] { root, child, below }) await w.Comment(p, Secret, w.Rina, w.Budi);

        await w.Send(w.Maya, HttpMethod.Post, $"/{child}/move", new MoveNoteRequest(null, null, true));

        Assert.Null(w.T.Verify().NotePages.Single(p => p.Id == child).ParentId);
        Assert.Equal([Secret], w.Texts(w.Rina, root));
        Assert.Empty(w.Texts(w.Rina, child).Concat(w.Texts(w.Rina, below)));
        Assert.Equal([Secret], w.Texts(w.Budi, child));
        Assert.Equal([Secret], w.Texts(w.Budi, below));
    }

    [Fact]
    public async Task Trash_keeps_notifications_but_a_restore_that_leaves_the_shared_parent_clears_them()
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook"); var child = await w.Page("Salaries", root);
        await w.Share(root, w.Rina); await w.Share(child, w.Budi);
        await w.Comment(child, Secret, w.Rina, w.Budi);

        await w.Send(w.Maya, HttpMethod.Delete, $"/{child}");
        Assert.Equal([Secret], w.Texts(w.Rina, child));                           // it can come back
        await w.Send(w.Maya, HttpMethod.Delete, $"/{root}");
        await w.Send(w.Maya, HttpMethod.Post, $"/{child}/restore");

        Assert.Empty(w.Texts(w.Rina, child));
        Assert.Equal([Secret], w.Texts(w.Budi, child));
    }

    [Fact]
    public async Task Deleting_a_comment_or_reply_replaces_only_its_own_text()
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Plan");
        await w.Share(page, w.Rina); await w.Share(page, w.Budi);
        var (thread, first) = await w.Comment(page, Secret, w.Rina, w.Budi);
        var reply = (await w.Send(w.Maya, HttpMethod.Post, $"/{page}/threads/{thread}/replies", new NoteReplyRequest("a reply", [w.Rina.Id])))
            .GetProperty("comments").EnumerateArray().Single(c => c.GetProperty("body").GetString() == "a reply").GetProperty("id").GetGuid();
        await w.Comment(page, "another", w.Rina);

        await w.Send(w.Maya, HttpMethod.Delete, $"/{page}/comments/{first}");
        Assert.Equal(new[] { "Message deleted", "a reply", "another" }.Order(), w.Texts(w.Rina, page));
        Assert.Equal(["Message deleted"], w.Texts(w.Budi, page));

        await w.Send(w.Maya, HttpMethod.Delete, $"/{page}/comments/{reply}");
        Assert.Equal(new[] { "Message deleted", "Message deleted", "another" }.Order(), w.Texts(w.Rina, page));
    }

    [Fact]
    public async Task Deleting_a_page_for_good_deletes_its_comments_texts_and_lifted_pages_drop_who_lost_them()
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook");
        await w.Share(root, w.Rina); await w.Share(root, w.Budi);
        var budis = await w.Page("Budi's own", root, w.Budi);
        await w.Comment(root, Secret, w.Rina); await w.Comment(budis, "on Budi's", w.Rina, w.Budi);

        await w.Send(w.Maya, HttpMethod.Delete, $"/{root}");
        await w.Send(w.Maya, HttpMethod.Delete, $"/{root}/purge");

        Assert.False(w.T.Verify().NotePages.Any(p => p.Id == root));
        Assert.Equal(["Message deleted"], w.Texts(w.Rina, root));
        Assert.Empty(w.Texts(w.Rina, budis));
        Assert.Equal(["on Budi's"], w.Texts(w.Budi, budis));
    }

    [Fact]
    public async Task Keys_name_their_source_and_sharing_or_mentioning_again_still_notifies_again()
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Plan");
        var share = await w.Share(page, w.Rina);
        Assert.Equal(share, await w.Share(page, w.Rina));
        for (var i = 0; i < 2; i++) await w.Send(w.Maya, HttpMethod.Post, $"/{page}/mentions", new { userIds = new[] { w.Rina.Id }, context = "see here" });
        var (_, comment) = await w.Comment(page, Secret, w.Rina);

        var keys = w.T.Verify().NotificationRequests.Where(r => r.TargetUrl == $"/notes/{page}").Select(r => r.IdempotencyKey).ToList();
        Assert.Equal(2, keys.Count(k => k.StartsWith($"notes-share-{share:N}-")));
        Assert.Equal(2, keys.Count(k => k.StartsWith($"notes-page-{page:N}-")));
        Assert.Contains($"notes-comment-{comment:N}-{w.Rina.Id:N}", keys);
        Assert.Equal(5, keys.Count);
        Assert.All(keys, k => Assert.True(k.Length <= 120));
    }

    /// Written at the same moment as the removal or the delete: the re-check after publishing undoes it.
    [Fact]
    public async Task A_notification_that_lands_just_after_the_change_is_undone()
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Plan");
        await w.Share(page, w.Budi);
        var gone = Guid.NewGuid();
        foreach (var u in new[] { w.Rina, w.Budi })                               // Rina has no access any more, the comment is gone
            await Gateway(w.T.Verify()).PublishInternalAsync("notes", "note.mention", "T", Secret, new NotificationTarget(UserId: u.Id),
                actorUserId: null, idempotencyKey: $"{NoteService.CommentKey(gone)}-{u.Id:N}", targetUrl: $"/notes/{page}");

        await w.Notes.RecheckNotificationsAsync(page, [w.Rina.Id, w.Budi.Id], gone, default);

        Assert.Empty(w.Texts(w.Rina, page));
        Assert.Equal(["Message deleted"], w.Texts(w.Budi, page));
    }

    /// Fails every SQL command that contains the text.
    internal sealed class Breaks(string sql) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default) =>
            c.CommandText.Contains(sql) ? throw new IOException(Secret) : base.ReaderExecutingAsync(c, e, r, ct);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken ct = default) =>
            c.CommandText.Contains(sql) ? throw new IOException(Secret) : base.NonQueryExecutingAsync(c, e, r, ct);
    }

    private static IPopDbContext Broken(World w, string sql) =>
        new(new DbContextOptionsBuilder<IPopDbContext>(w.T.Options).AddInterceptors(new Breaks(sql)).Options);

    /// Out of "Line 2": left, removed, deleted with the room, or taken out of the project the room belongs to.
    internal static async Task OutOfRoom(IPopDbContext db, World w, string how, ILoggerFactory? logs = null)
    {
        if (how == "project")
        {
            var id = (await new ProjectService(w.T.Verify()).CreateProjectAsync(w.Maya.Id, new CreateProjectRequest("P", null, 2026, w.Maya.Id, null, null, null, null), default)).Project!.Id;
            w.T.Db.ProjectMembers.Add(new ProjectMember { Id = Guid.NewGuid(), ProjectId = id, UserId = w.Rina.Id, Role = "member", JoinedAt = DateTime.UtcNow }); w.T.Db.SaveChanges();
            await w.T.Verify().ProjectRooms.Where(r => r.ProjectId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.RoomId, w.Line2));
            var done = await new ProjectService(db, log: logs?.CreateLogger<ProjectService>()).RemoveMemberAsync(w.Maya.Id, id, w.Rina.Id, default);
            Assert.True(done.Success, done.Error);
            return;
        }
        var chat = new ChatService(db, log: logs?.CreateLogger<ChatService>());
        if (how == "deleted") Assert.True((await chat.DeleteGroupForEveryoneAsync(w.Maya.Id, w.Line2, "Line 2", default)).Success);
        else Assert.True((how == "removed" ? await chat.RemoveMemberAsync(w.Maya.Id, w.Line2, w.Rina.Id, default) : await chat.LeaveGroupAsync(w.Rina.Id, w.Line2, default)).Success);
    }

    [Theory]
    [InlineData("left")]
    [InlineData("removed")]
    [InlineData("deleted")]
    [InlineData("project")]
    public async Task Out_of_a_chat_room_clears_the_notes_and_sub_notes_only_the_room_opened(string how)
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook"); var child = await w.Page("Salaries", root); var second = await w.Page("Second"); var other = await w.Page("Elsewhere");
        await w.Share(root, room: w.Line2); await w.Share(second, room: w.Line2);
        var kept = await w.Page("Own share", root); await w.Share(kept, w.Rina); await w.Share(other, w.Rina); await w.Share(root, w.Budi);
        foreach (var p in new[] { root, child, second, kept, other }) await w.Comment(p, Secret, w.Rina, w.Budi);

        await OutOfRoom(w.T.Verify(), w, how);

        foreach (var p in new[] { root, child, second }) Assert.Empty(w.Texts(w.Rina, p));
        foreach (var p in new[] { kept, other }) Assert.Equal([Secret], w.Texts(w.Rina, p));
        foreach (var p in new[] { root, child, kept }) Assert.Equal([Secret], w.Texts(w.Budi, p));
        Assert.Equal(how == "deleted" ? [] : [Secret], w.Texts(w.Budi, second));   // Budi stays in the room unless it is gone
    }

    [Theory]
    [InlineData("left")]
    [InlineData("removed")]
    [InlineData("deleted")]
    [InlineData("project")]
    public async Task A_failed_clean_up_never_fails_the_leaving_and_is_logged_without_content(string how)
    {
        await using var w = await World.StartAsync();
        await w.Share(await w.Page("Plan"), room: w.Line2);
        using var logs = new ChatLogCapture();
        using var factory = new LoggerFactory([logs]);
        await using (var db = Broken(w, "\"NoteShares\"")) await OutOfRoom(db, w, how, factory);

        Assert.False(w.T.Verify().ChatRoomMembers.Any(m => m.RoomId == w.Line2 && m.UserId == w.Rina.Id && m.LeftAt == null));
        var line = Assert.Single(logs.Lines, l => l.Text.Contains("Notes:")).Text;
        Assert.DoesNotContain(Secret, line);
    }

    /// The clean-up itself breaks: while the notifications are looked up, or while their removal is saved.
    [Theory]
    [InlineData("FROM \"NotificationDeliveries\"")]
    [InlineData("DELETE FROM \"NotificationDeliveries\"")]
    public async Task A_failure_while_removing_or_saving_is_logged_without_content_and_leaves_nothing_half_done(string sql)
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Plan"); await w.Share(page, room: w.Line2);
        await w.Comment(page, Secret, w.Rina);
        await w.T.Verify().ChatRoomMembers.Where(m => m.RoomId == w.Line2 && m.UserId == w.Rina.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.LeftAt, DateTime.UtcNow));
        using var logs = new ChatLogCapture();
        using var factory = new LoggerFactory([logs]);
        await using var db = Broken(w, sql);

        await NoteService.ClearRoomNotificationsAsync(db, w.Line2, [w.Rina.Id], factory.CreateLogger<NoteService>());

        var line = Assert.Single(logs.Lines, l => l.Text.Contains("Notes:")).Text;
        Assert.DoesNotContain(Secret, line);
        Assert.Equal([Secret], w.Texts(w.Rina, page));
        Assert.DoesNotContain(db.ChangeTracker.Entries(), e => e.State is not EntityState.Unchanged);   // the caller's next save is not affected
    }

    [Fact]
    public async Task A_failed_re_check_is_logged_and_does_not_throw()
    {
        await using var w = await World.StartAsync();
        var page = await w.Page("Plan");
        using var logs = new ChatLogCapture();
        using var factory = new LoggerFactory([logs]);
        await using (var db = Broken(w, "\"NoteShares\"")) await new NoteService(db, factory.CreateLogger<NoteService>()).RecheckNotificationsAsync(page, [w.Rina.Id], null, default);
        var line = Assert.Single(logs.Lines, l => l.Text.Contains("re-checking")).Text;
        Assert.Contains(page.ToString(), line);
        Assert.DoesNotContain(Secret, line);
    }

    [Fact]
    public async Task A_restore_that_fails_half_way_leaves_the_page_in_trash_to_try_again()
    {
        await using var w = await World.StartAsync();
        var root = await w.Page("Handbook"); var child = await w.Page("Salaries", root);
        await w.Send(w.Maya, HttpMethod.Delete, $"/{child}"); await w.Send(w.Maya, HttpMethod.Delete, $"/{root}");

        await using (var db = Broken(w, "\"ParentId\" = NULL")) await Assert.ThrowsAsync<IOException>(() => new NoteService(db).RestoreAsync(w.Maya.Id, child, default));
        Assert.NotNull(w.T.Verify().NotePages.Single(p => p.Id == child).DeletedAt);

        await w.Send(w.Maya, HttpMethod.Post, $"/{child}/restore");
        var page = w.T.Verify().NotePages.Single(p => p.Id == child);
        Assert.Equal(((DateTime?)null, (Guid?)null), (page.DeletedAt, page.ParentId));
    }
}
