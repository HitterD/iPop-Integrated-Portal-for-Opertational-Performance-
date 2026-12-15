using IPop.Application.Hub;
using IPop.Infrastructure.Hub;
using Xunit;

namespace IPop.Tests;

/// The Hub (docs/superpowers/specs/2026-11-21-the-hub-design.md, BIGIS 68): the cross-department rule, the opening
/// post, New → Ongoing, asks answered by a reply (not by "I need more time"), threads with "Replying to", reactions,
/// Noted, pinned answer, edit/delete, reminders, Seen by and read marking. Privacy: HubPrivacyTests.
public class HubTests
{
    [Fact]
    public async Task Create_requires_someone_from_another_department_and_makes_an_opening_post()
    {
        var w = HubWorld.Make();
        var alone = await w.Hub.CreateAsync(w.Rina.Id, new CreateHubTopicRequest("idea", "Plain box", "OK?", null, []), default);
        Assert.Equal("rule", alone.Error);
        var sameDept = await w.Hub.CreateAsync(w.Rina.Id, new CreateHubTopicRequest("idea", "Plain box", "OK?", null, [w.Yuli.Id]), default);
        Assert.Equal("rule", sameDept.Error);

        var ok = await w.StartAsync(w.Dedi.Id);
        Assert.Equal(HubStatus.New, ok.Status);
        Assert.Equal(2, ok.People.Count);
        var op = Assert.Single(ok.Posts, p => p.Kind == "op");
        Assert.Equal("Dedi, how much packaging is left?", op.Body);
        Assert.Equal(w.Rina.Id, op.Author!.Id);
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.topic_new" && s.To.SequenceEqual([w.Dedi.Id]));
    }

    [Fact]
    public async Task New_topic_can_ask_one_person_and_adopt_files_uploaded_in_the_modal()
    {
        var w = HubWorld.Make();
        var mine = w.AddFile(w.Rina.Id, "roster.png");
        var theirs = w.AddFile(w.Dedi.Id, "not-mine.pdf");
        var r = await w.Hub.CreateAsync(w.Rina.Id, new CreateHubTopicRequest("clarity", "Meal allowance", "Per shift or per day?", null,
            [w.Dedi.Id], [mine.Id, theirs.Id], w.Dedi.Id), default);
        Assert.True(r.Success, r.Message);
        var op = r.Value!.Posts.Single(p => p.Kind == "op");
        Assert.Equal([mine.Id], op.Files.Select(f => f.Id));          // somebody else's upload is never adopted
        Assert.Equal(w.Dedi.Id, op.AskTo);
        Assert.Equal(1, await w.Hub.WaitingCountAsync(w.Dedi.Id, default));
        Assert.True(r.Value.CanSolve);
        Assert.True((await w.Hub.GetAsync(w.Dedi.Id, r.Value.Id, false, default)).Value!.CanSolve);   // asked → may solve
        Assert.True((await w.People.AddMembersAsync(w.Rina.Id, r.Value.Id, new AddHubMembersRequest([w.Yuli.Id]), default)).Success);
        Assert.False((await w.Hub.GetAsync(w.Yuli.Id, r.Value.Id, false, default)).Value!.CanSolve);
    }

    [Fact]
    public async Task First_reply_from_someone_else_makes_it_ongoing_and_answers_their_ask()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var asked = await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi, how much is left?", null, w.Dedi.Id, null), default);
        Assert.Equal(HubStatus.New, asked.Value!.Status);                       // the starter's own post doesn't count
        Assert.Equal(1, await w.Hub.WaitingCountAsync(w.Dedi.Id, default));
        Assert.True((await w.Hub.ListAsync(w.Dedi.Id, "mine", null, default)).Topics.Single().WaitingForMe);

        var question = asked.Value.Posts.Last();
        var answer = await w.Hub.PostAsync(w.Dedi.Id, topic.Id, new CreateHubPostRequest("18,6 juta sachets.", question.Id, null, null), default);
        Assert.Equal(HubStatus.Ongoing, answer.Value!.Status);
        Assert.All(answer.Value.Asks, a => Assert.NotNull(a.AnsweredAt));
        Assert.Equal(0, await w.Hub.WaitingCountAsync(w.Dedi.Id, default));
        Assert.Contains(w.Rt.Events, e => e.Evt == HubEvents.Changed);
    }

    [Fact]
    public async Task I_need_more_time_does_not_answer_the_question()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var asked = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi?", null, w.Dedi.Id, null), default)).Value!;
        var hold = await w.Hub.PostAsync(w.Dedi.Id, topic.Id, new CreateHubPostRequest("I need a bit more time.", asked.Posts.Last().Id, null, null, Holding: true), default);
        Assert.True(hold.Success, hold.Message);
        Assert.Null(hold.Value!.Asks.Single().AnsweredAt);
        Assert.True(hold.Value.Posts.Last().Holding);
        Assert.Equal(1, await w.Hub.WaitingCountAsync(w.Dedi.Id, default));

        await w.Hub.PostAsync(w.Dedi.Id, topic.Id, new CreateHubPostRequest("Now: 18,6 juta.", null, null, null), default);
        Assert.Equal(0, await w.Hub.WaitingCountAsync(w.Dedi.Id, default));
    }

    [Fact]
    public async Task Replies_stay_one_level_and_remember_whom_they_answer()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var op = topic.Posts.Single(p => p.Kind == "op");
        var top = (await w.Hub.PostAsync(w.Dedi.Id, topic.Id, new CreateHubPostRequest("Top", op.Id, null, null), default)).Value!.Posts.Last();
        Assert.Null(top.ParentId);                                              // a reply to the opening post is a top post
        Assert.Null(top.ReplyToId);
        var child = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Child", top.Id, null, null), default)).Value!.Posts.Last();
        var grand = (await w.Hub.PostAsync(w.Dedi.Id, topic.Id, new CreateHubPostRequest("Grandchild", child.Id, null, null), default)).Value!.Posts.Last();
        Assert.Equal(top.Id, grand.ParentId);
        Assert.Equal(child.Id, grand.ReplyToId);
        Assert.Equal("Rina Wulandari", grand.ReplyToName);
        Assert.Equal("Child", grand.ReplyQuote);
    }

    [Fact]
    public async Task Replying_to_a_deleted_reply_is_refused()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "Soon gone");
        await w.Hub.DeletePostAsync(w.Dedi.Id, topic.Id, post, default);
        var r = await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Answering it", post, null, null), default);
        Assert.Equal("invalid", r.Error);
    }

    [Fact]
    public async Task Mentions_notify_members_and_departments_but_never_give_access()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var body = $"Ping @[Dedi Prakoso](u:{w.Dedi.Id:D}) and @[Lina Hartono](u:{w.Lina.Id:D}) and @[Marketing](d:{w.T.Db.Users.Find(w.Yuli.Id)!.DepartmentId:D})";
        var r = await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest(body, null, null, null), default);
        Assert.True(r.Success, r.Message);
        var mention = Assert.Single(w.Gw.Sent, s => s.Type == "hub.mention");
        Assert.Equal(new[] { w.Dedi.Id, w.Yuli.Id }.Order(), mention.To.Order());   // Lina isn't in the topic: no notification, no access
        Assert.DoesNotContain("@[", mention.Message);
        Assert.Equal("not_found", (await w.Hub.GetAsync(w.Lina.Id, topic.Id, false, default)).Error);
        Assert.Equal(3, r.Value!.People.Count);
    }

    [Fact]
    public async Task Reactions_toggle_per_emoji_and_reject_others()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "Stock lasts until March.");
        var a = await w.Hub.ReactAsync(w.Rina.Id, topic.Id, post, "👍", default);
        var b = await w.Hub.ReactAsync(w.Yuli.Id, topic.Id, post, "👍", default);
        await w.Hub.ReactAsync(w.Yuli.Id, topic.Id, post, "👀", default);
        var p = b.Value!.Posts.Single(x => x.Id == post);
        Assert.Equal(2, p.Reactions!.Single(r => r.Emoji == "👍").Count);
        Assert.True(a.Value!.Posts.Single(x => x.Id == post).Reactions!.Single().Mine);
        var off = await w.Hub.ReactAsync(w.Rina.Id, topic.Id, post, "👍", default);
        Assert.Equal(1, off.Value!.Posts.Single(x => x.Id == post).Reactions!.Single(r => r.Emoji == "👍").Count);
        Assert.Equal(["👍", "👀"], off.Value.Posts.Single(x => x.Id == post).Reactions!.Select(r => r.Emoji));
        Assert.Equal("invalid", (await w.Hub.ReactAsync(w.Rina.Id, topic.Id, post, "💩", default)).Error);
        // The opening post takes reactions and Noted too.
        var op = topic.Posts.Single(x => x.Kind == "op").Id;
        Assert.True((await w.Hub.ReactAsync(w.Dedi.Id, topic.Id, op, "✅", default)).Success);
        Assert.True((await w.Hub.NoteAsync(w.Dedi.Id, topic.Id, op, default)).Success);
    }

    [Fact]
    public async Task Remind_is_limited_to_once_an_hour()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var t = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi?", null, w.Dedi.Id, null), default)).Value!;
        var ask = t.Asks.Single();
        Assert.True((await w.Hub.RemindAsync(w.Rina.Id, topic.Id, ask.Id, default)).Success);
        Assert.Equal("rate_limited", (await w.Hub.RemindAsync(w.Rina.Id, topic.Id, ask.Id, default)).Error);
        Assert.NotNull((await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!.Asks.Single().LastRemindedAt);  // "Reminded" survives a reload
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.remind" && s.To.SequenceEqual([w.Dedi.Id]));
    }

    [Fact]
    public async Task Worker_reminds_on_day_two_and_tells_the_head_on_day_three_without_the_topic()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi?", null, w.Dedi.Id, null), default);
        var asked = w.T.Db.HubAsks.Single().CreatedAt;
        var monday = asked.Date.AddDays(((int)DayOfWeek.Monday - (int)asked.DayOfWeek + 7) % 7);
        w.T.Db.HubAsks.Single().CreatedAt = monday.AddHours(9);
        await w.T.Db.SaveChangesAsync();

        Assert.Equal(0, await w.Hub.RunRemindersAsync(monday.AddDays(1).AddHours(9), default));
        Assert.Equal(1, await w.Hub.RunRemindersAsync(monday.AddDays(2).AddHours(9), default));
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.remind" && s.To.SequenceEqual([w.Dedi.Id]));
        Assert.Equal(1, await w.Hub.RunRemindersAsync(monday.AddDays(3).AddHours(9), default));
        var head = w.Gw.Sent.Single(s => s.Type == "hub.head_reminder");
        Assert.Equal([w.Head.Id], head.To);
        Assert.DoesNotContain("Mocca", head.Title + head.Message);
        Assert.Equal(0, await w.Hub.RunRemindersAsync(monday.AddDays(4).AddHours(9), default));
    }

    [Fact]
    public void Working_days_skip_weekends()
    {
        var friday = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
        Assert.Equal(1, HubService.WorkingDaysBetween(friday, friday.AddDays(3)));   // Fri → Mon
        Assert.False(HubService.IsLate(friday, friday.AddDays(4)));                   // Tue: 2 working days
        Assert.True(HubService.IsLate(friday, friday.AddDays(5)));                    // Wed: 3
    }

    [Fact]
    public async Task Reading_only_counts_when_marked_and_peek_leaves_it_unread()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("New info", null, null, null), default);
        Assert.True((await w.Hub.ListAsync(w.Dedi.Id, "all", null, default)).Topics.Single().Unread);

        // A background refresh (tab hidden or not focused) peeks: still unread, Seen by unchanged.
        var peek = await w.Hub.GetAsync(w.Dedi.Id, topic.Id, false, default);
        Assert.Contains(peek.Value!.Posts, p => p.IsNew || peek.Value.ReadUpTo is null);
        Assert.True((await w.Hub.ListAsync(w.Dedi.Id, "all", null, default)).Topics.Single().Unread);
        Assert.Equal(1, peek.Value.Seen.Seen);

        Assert.True((await w.Hub.MarkReadAsync(w.Dedi.Id, topic.Id, default)).Value);
        Assert.False((await w.Hub.ListAsync(w.Dedi.Id, "all", null, default)).Topics.Single().Unread);
        Assert.False((await w.Hub.MarkReadAsync(w.Dedi.Id, topic.Id, default)).Value);        // nothing new: no push storm
        Assert.Equal(2, (await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!.Seen.Seen);
    }

    [Fact]
    public async Task My_own_actions_never_make_the_topic_unread_for_me()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "Stop after March.");
        await w.Hub.MarkReadAsync(w.Rina.Id, topic.Id, default);
        await w.Hub.PinAsync(w.Rina.Id, topic.Id, post, default);
        await w.People.AddMembersAsync(w.Rina.Id, topic.Id, new AddHubMembersRequest([w.Lina.Id]), default);
        Assert.False((await w.Hub.ListAsync(w.Rina.Id, "all", null, default)).Topics.Single().Unread);
    }

    [Fact]
    public async Task Only_the_author_can_edit_and_the_post_says_edited()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "About 290.000 a month");
        Assert.Equal("forbidden", (await w.Hub.EditPostAsync(w.Rina.Id, topic.Id, post, new EditHubPostRequest("hacked"), default)).Error);
        var r = await w.Hub.EditPostAsync(w.Dedi.Id, topic.Id, post, new EditHubPostRequest("About 300.000 a month"), default);
        Assert.True(r.Success, r.Message);
        var p = r.Value!.Posts.Single(x => x.Id == post);
        Assert.Equal("About 300.000 a month", p.Body);
        Assert.NotNull(p.EditedAt);
        Assert.Equal("invalid", (await w.Hub.EditPostAsync(w.Dedi.Id, topic.Id, post, new EditHubPostRequest("  "), default)).Error);

        // The starter edits the opening post; it can't be deleted.
        var op = topic.Posts.Single(x => x.Kind == "op").Id;
        var e = await w.Hub.EditPostAsync(w.Rina.Id, topic.Id, op, new EditHubPostRequest("Dedi, how many cartons are left?"), default);
        Assert.Equal("Dedi, how many cartons are left?", e.Value!.Need);
        Assert.Equal("invalid", (await w.Hub.DeletePostAsync(w.Rina.Id, topic.Id, op, default)).Error);
    }

    [Fact]
    public async Task Deleting_a_reply_keeps_a_line_and_drops_its_question_reactions_and_files()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var file = w.AddFile(w.Rina.Id);
        await w.Hub.LinkUploadAsync(w.Rina.Id, topic.Id, file.Id, default);
        var t = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Dedi, can you check stock?", null, w.Dedi.Id, [file.Id]), default)).Value!;
        var post = t.Posts.Last().Id;
        Assert.Single(t.Files);
        Assert.Equal(["a.pdf"], (await w.Hub.ListAsync(w.Dedi.Id, "all", null, default)).Topics.Single().Files!);
        await w.Hub.ReactAsync(w.Dedi.Id, topic.Id, post, "👀", default);
        Assert.Equal("forbidden", (await w.Hub.DeletePostAsync(w.Dedi.Id, topic.Id, post, default)).Error);

        var r = await w.Hub.DeletePostAsync(w.Rina.Id, topic.Id, post, default);
        var p = r.Value!.Posts.Single(x => x.Id == post);
        Assert.True(p.Deleted);
        Assert.Equal("", p.Body);
        Assert.Empty(p.Reactions!);
        Assert.Empty(r.Value.Files);                                            // gone from the files list too
        Assert.Equal(0, await w.Hub.WaitingCountAsync(w.Dedi.Id, default));
        var row = (await w.Hub.ListAsync(w.Rina.Id, "all", null, default)).Topics.Single();
        Assert.Equal(0, row.Replies);
        Assert.Empty(row.Files!);                                               // and from the file search
        Assert.Equal("invalid", (await w.Hub.NoteAsync(w.Dedi.Id, topic.Id, post, default)).Error);
    }

    [Fact]
    public async Task Noted_toggles_and_lists_who_noted_but_not_on_your_own_post()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "Stock lasts until March.");
        Assert.Equal("invalid", (await w.Hub.NoteAsync(w.Dedi.Id, topic.Id, post, default)).Error);
        await w.Hub.NoteAsync(w.Rina.Id, topic.Id, post, default);
        var b = await w.Hub.NoteAsync(w.Yuli.Id, topic.Id, post, default);
        Assert.Equal(2, b.Value!.Posts.Single(x => x.Id == post).NotedBy!.Count);
        var undo = await w.Hub.NoteAsync(w.Rina.Id, topic.Id, post, default);
        Assert.Single(undo.Value!.Posts.Single(x => x.Id == post).NotedBy!);
    }

    [Fact]
    public async Task Pinned_answer_is_one_reply_toggles_and_clears_on_delete()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "Stop buying after the March PO.");
        var r = await w.Hub.PinAsync(w.Rina.Id, topic.Id, post, default);
        Assert.Equal(post, r.Value!.PinnedPostId);
        Assert.True(r.Value.Posts.Single(x => x.Id == post).Pinned);
        Assert.Contains(r.Value.Posts, x => x.Kind == "system" && x.Event == "pinned" && x.Body == "Rina Wulandari pinned Dedi Prakoso’s reply as the answer");
        Assert.Null((await w.Hub.PinAsync(w.Rina.Id, topic.Id, post, default)).Value!.PinnedPostId);
        await w.Hub.PinAsync(w.Rina.Id, topic.Id, post, default);
        Assert.Null((await w.Hub.DeletePostAsync(w.Dedi.Id, topic.Id, post, default)).Value!.PinnedPostId);
        var op = topic.Posts.Single(x => x.Kind == "op").Id;
        Assert.Equal("invalid", (await w.Hub.PinAsync(w.Rina.Id, topic.Id, op, default)).Error);
    }

    [Fact]
    public async Task Seen_by_counts_members_who_read_the_latest_post()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var first = (await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!.Seen;
        Assert.Equal((1, 3), (first.Seen, first.Total));
        var dedi = (await w.Hub.GetAsync(w.Dedi.Id, topic.Id, true, default)).Value!.Seen;
        Assert.Equal(2, dedi.Seen);
        var after = (await w.Hub.PostAsync(w.Dedi.Id, topic.Id, new CreateHubPostRequest("Checking.", null, null, null), default)).Value!.Seen;
        Assert.Equal(1, after.Seen);
        Assert.Equal(2, after.NotYet.Count);
    }

    [Fact]
    public async Task List_shows_overdue_and_waiting_requests()
    {
        var w = HubWorld.Make();
        var r = await w.Hub.CreateAsync(w.Rina.Id, new CreateHubTopicRequest("problem", "VPN drops", "Router log?", DateTime.UtcNow.AddDays(-3), [w.Dedi.Id]), default);
        await w.People.RequestAccessAsync(w.Lina.Id, r.Value!.Id, new HubAccessRequestBody("I need it"), default);
        var row = (await w.Hub.ListAsync(w.Dedi.Id, "all", null, default)).Topics.Single();
        Assert.True(row.Overdue);
        Assert.Equal(1, row.Requests);
    }
}

/// The Hub is reachable on every screen: the desktop sidebar (hub.use) and the phone's More sheet.
public class HubNavTests
{
    [Fact]
    public void Phone_more_sheet_lists_the_hub_with_its_badge()
    {
        var hub = IPop.Application.Shell.PhoneTabs.Find("/hub");
        Assert.NotNull(hub);
        Assert.Equal(HubEvents.BadgeKey, hub!.BadgeKey);
        Assert.Contains(IPop.Application.Shell.PhoneTabs.More(IPop.Application.Shell.PhoneTabs.Default, false), m => m.Href == "/hub");
    }

    [Fact]
    public void Notifications_from_the_hub_wear_the_hub_module()
    {
        Assert.Equal("hub", IPop.Web.Services.NotificationModules.For("system", "Rina needs you in The Hub", "/hub/123").Key);
        Assert.Equal("hub", IPop.Web.Services.NotificationModules.For("hub.remind", "x", null).Key);
    }
}
