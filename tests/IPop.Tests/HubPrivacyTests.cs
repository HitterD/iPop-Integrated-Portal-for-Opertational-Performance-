using IPop.Application.Hub;
using IPop.Infrastructure.Hub;
using Xunit;

namespace IPop.Tests;

/// Every Hub topic is private (BIGIS 68): someone who isn't in it can't read the topic, a reply, a file or the
/// resolution, and can't change anything. From a shared link they only learn who started it and how many are in it,
/// and can ask to join. Invite, leave and remove change access at once.
public class HubPrivacyTests
{
    [Fact]
    public async Task Outsiders_get_not_found_for_every_read_and_write()
    {
        var w = HubWorld.Make();
        var (topic, post) = await w.WithReplyAsync(w.Dedi.Id, "Stock lasts until March.");
        var point = (await w.AddPointAsync(topic.Id)).Resolution.Points.Single();
        var lina = w.Lina.Id;

        Assert.Equal("not_found", (await w.Hub.GetAsync(lina, topic.Id, false, default)).Error);
        Assert.Equal("not_found", (await w.Hub.MarkReadAsync(lina, topic.Id, default)).Error);
        Assert.Empty((await w.Hub.ListAsync(lina, "all", null, default)).Topics);
        Assert.Empty((await w.Hub.ListAsync(lina, "all", "Mocca", default)).Topics);
        Assert.Equal("not_found", (await w.Hub.PostAsync(lina, topic.Id, new CreateHubPostRequest("hi", null, null, null), default)).Error);
        Assert.Equal("not_found", (await w.Hub.PostAsync(lina, topic.Id, new CreateHubPostRequest("hi", post, null, null), default)).Error);
        Assert.Equal("not_found", (await w.Hub.EditPostAsync(lina, topic.Id, post, new EditHubPostRequest("x"), default)).Error);
        Assert.Equal("not_found", (await w.Hub.DeletePostAsync(lina, topic.Id, post, default)).Error);
        Assert.Equal("not_found", (await w.Hub.NoteAsync(lina, topic.Id, post, default)).Error);
        Assert.Equal("not_found", (await w.Hub.ReactAsync(lina, topic.Id, post, "👍", default)).Error);
        Assert.Equal("not_found", (await w.Hub.PinAsync(lina, topic.Id, post, default)).Error);
        Assert.Equal("not_found", (await w.Hub.LinkUploadAsync(lina, topic.Id, Guid.NewGuid(), default)).Error);
        Assert.False(await w.Hub.IsMemberAsync(lina, topic.Id, default));

        Assert.Equal("not_found", (await w.Res.AddPointAsync(lina, topic.Id, new HubPointRequest("note", "x", null, null), default)).Error);
        Assert.Equal("not_found", (await w.Res.EditPointAsync(lina, topic.Id, point.Id, new HubPointRequest("note", "x", null, null), default)).Error);
        Assert.Equal("not_found", (await w.Res.RemovePointAsync(lina, topic.Id, point.Id, default)).Error);
        Assert.Equal("not_found", (await w.Res.AgreeAsync(lina, topic.Id, true, default)).Error);
        Assert.Equal("not_found", (await w.Res.CreateTaskAsync(lina, topic.Id, point.Id, Guid.NewGuid(), default)).Error);
        Assert.Equal("not_found", (await w.Res.SolveAsync(lina, topic.Id, new HubSolveRequest(true, null), default)).Error);
        Assert.Equal("not_found", (await w.Res.ReopenAsync(lina, topic.Id, new HubReopenRequest("because"), default)).Error);
        Assert.Equal("not_found", (await w.People.AddMembersAsync(lina, topic.Id, new AddHubMembersRequest([lina]), default)).Error);
        Assert.Equal("not_found", (await w.People.RemoveAsync(lina, topic.Id, w.Dedi.Id, default)).Error);
        Assert.Equal("not_found", (await w.People.LeaveAsync(lina, topic.Id, default)).Error);
        // Not one notification about the topic reached her.
        Assert.DoesNotContain(w.Gw.Sent, s => s.To.Contains(lina));
    }

    [Fact]
    public async Task Files_are_readable_by_members_only_once_posted()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        var policy = new HubAttachmentPolicy(w.T.Db);
        var file = w.AddFile(w.Rina.Id);
        await w.Hub.LinkUploadAsync(w.Rina.Id, topic.Id, file.Id, default);
        // Uploaded but not posted: only the uploader, and it isn't in the topic's file list.
        Assert.True(await policy.CanReadAsync(file.Id, w.Rina.Id, default));
        Assert.False(await policy.CanReadAsync(file.Id, w.Dedi.Id, default));
        Assert.Empty((await w.Hub.GetAsync(w.Dedi.Id, topic.Id, false, default)).Value!.Files);

        var t = (await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Plan attached", null, null, [file.Id]), default)).Value!;
        Assert.True(await policy.CanReadAsync(file.Id, w.Dedi.Id, default));
        Assert.False(await policy.CanReadAsync(file.Id, w.Lina.Id, default));
        Assert.False(await policy.CanReadAsync(file.Id, w.Head.Id, default));

        // A pending upload for a topic that doesn't exist yet is the uploader's alone.
        var pending = w.AddFile(w.Dedi.Id, "draft.png");
        Assert.True(await policy.CanReadAsync(pending.Id, w.Dedi.Id, default));
        Assert.False(await policy.CanReadAsync(pending.Id, w.Rina.Id, default));

        // Deleting the reply takes the file away from the others.
        await w.Hub.DeletePostAsync(w.Rina.Id, topic.Id, t.Posts.Last().Id, default);
        Assert.False(await policy.CanReadAsync(file.Id, w.Dedi.Id, default));
    }

    [Fact]
    public async Task The_gate_shows_starter_and_count_but_never_the_content()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var gate = await w.People.GateAsync(w.Lina.Id, topic.Id, default);
        Assert.True(gate.Success);
        Assert.False(gate.Value!.Member);
        Assert.Equal(("Rina Wulandari", 3, null), (gate.Value.StartedBy.Name, gate.Value.People, gate.Value.MyRequest));
        var json = System.Text.Json.JsonSerializer.Serialize(gate.Value);
        Assert.DoesNotContain("Mocca", json);
        Assert.DoesNotContain("packaging", json);
        Assert.DoesNotContain("Dedi", json);
        Assert.True((await w.People.GateAsync(w.Dedi.Id, topic.Id, default)).Value!.Member);
        Assert.Equal("not_found", (await w.People.GateAsync(w.Lina.Id, Guid.NewGuid(), default)).Error);
    }

    [Fact]
    public async Task Request_access_reaches_every_member_and_any_member_lets_in()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        var sent = await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody("I post the closing journal."), default);
        Assert.Equal("waiting", sent.Value!.MyRequest);
        Assert.Equal("waiting", (await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody("again"), default)).Value!.MyRequest);
        Assert.Single(w.T.Db.HubAccessRequests);                                 // asking twice doesn't spam
        var note = Assert.Single(w.Gw.Sent, s => s.Type == "hub.access_request");
        Assert.Equal(new[] { w.Rina.Id, w.Dedi.Id, w.Yuli.Id }.Order(), note.To.Order());
        Assert.Equal("not_found", (await w.Hub.GetAsync(w.Lina.Id, topic.Id, false, default)).Error);   // still nothing to read

        var t = (await w.Hub.GetAsync(w.Yuli.Id, topic.Id, false, default)).Value!;
        var req = Assert.Single(t.Requests);
        Assert.Equal("I post the closing journal.", req.Reason);
        Assert.Equal("not_found", (await w.People.LetInAsync(w.Lina.Id, topic.Id, req.Id, default)).Error);   // can't let herself in
        var let = await w.People.LetInAsync(w.Yuli.Id, topic.Id, req.Id, default);
        Assert.Contains(let.Value!.Posts, p => p.Event == "let_in" && p.Body == "Yuli Astuti let Lina Hartono in");
        Assert.Empty(let.Value.Requests);
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.access_granted" && s.To.SequenceEqual([w.Lina.Id]));
        // She sees the whole history now, including the opening post.
        Assert.Contains((await w.Hub.GetAsync(w.Lina.Id, topic.Id, true, default)).Value!.Posts, p => p.Kind == "op");
        Assert.Equal("invalid", (await w.People.DeclineAsync(w.Dedi.Id, topic.Id, req.Id, default)).Error);   // already answered
    }

    [Fact]
    public async Task Decline_and_cancel_tell_nothing_about_the_topic()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody(null), default);
        var cancelled = await w.People.CancelRequestAsync(w.Lina.Id, topic.Id, default);
        Assert.Null(cancelled.Value!.MyRequest);
        await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody(null), default);
        var req = (await w.Hub.GetAsync(w.Dedi.Id, topic.Id, false, default)).Value!.Requests.Single();
        Assert.True((await w.People.DeclineAsync(w.Dedi.Id, topic.Id, req.Id, default)).Success);
        var told = Assert.Single(w.Gw.Sent, s => s.Type == "hub.access_declined");
        Assert.DoesNotContain("Mocca", told.Title + told.Message);
        Assert.Equal("declined", (await w.People.GateAsync(w.Lina.Id, topic.Id, default)).Value!.MyRequest);
        Assert.Equal("not_found", (await w.Hub.GetAsync(w.Lina.Id, topic.Id, false, default)).Error);
    }

    [Fact]
    public async Task Any_member_invites_and_the_newcomer_sees_everything()
    {
        var w = HubWorld.Make();
        var (topic, _) = await w.WithReplyAsync(w.Dedi.Id, "Earlier reply");
        var r = await w.People.AddMembersAsync(w.Dedi.Id, topic.Id, new AddHubMembersRequest([w.Lina.Id, w.Head.Id]), default);
        Assert.Equal(5, r.Value!.People.Count);
        Assert.Contains(r.Value.Posts, p => p.Event == "added" && p.Body == "Dedi Prakoso added Lina Hartono and Hendra Head");
        var seen = (await w.Hub.GetAsync(w.Lina.Id, topic.Id, true, default)).Value!;
        Assert.Contains(seen.Posts, p => p.Body == "Earlier reply");
        Assert.Contains(w.Gw.Sent, s => s.Type == "hub.added" && s.To.Contains(w.Lina.Id));
        Assert.Equal("invalid", (await w.People.AddMembersAsync(w.Dedi.Id, topic.Id, new AddHubMembersRequest([w.Lina.Id]), default)).Error);
    }

    [Fact]
    public async Task Leave_and_remove_take_access_away_at_once()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id, w.Yuli.Id);
        await w.Hub.PostAsync(w.Rina.Id, topic.Id, new CreateHubPostRequest("Yuli?", null, w.Yuli.Id, null), default);
        Assert.Equal("rule", (await w.People.LeaveAsync(w.Rina.Id, topic.Id, default)).Error);          // the starter stays
        Assert.Equal("forbidden", (await w.People.RemoveAsync(w.Dedi.Id, topic.Id, w.Yuli.Id, default)).Error);   // only the starter removes

        var removed = await w.People.RemoveAsync(w.Rina.Id, topic.Id, w.Yuli.Id, default);
        Assert.Contains(removed.Value!.Posts, p => p.Event == "removed" && p.Body == "Rina Wulandari removed Yuli Astuti");
        Assert.Equal("not_found", (await w.Hub.GetAsync(w.Yuli.Id, topic.Id, false, default)).Error);
        Assert.Equal(0, await w.Hub.WaitingCountAsync(w.Yuli.Id, default));                             // her open question went too
        Assert.Contains(w.Rt.Events, e => e.Evt == HubEvents.Changed && e.To.Contains("1003"));         // her screen lets go

        Assert.True((await w.People.LeaveAsync(w.Dedi.Id, topic.Id, default)).Success);
        Assert.Equal("not_found", (await w.Hub.GetAsync(w.Dedi.Id, topic.Id, false, default)).Error);
        Assert.Contains((await w.Hub.GetAsync(w.Rina.Id, topic.Id, false, default)).Value!.Posts, p => p.Event == "left" && p.Body == "Dedi Prakoso left the topic");
    }

    [Fact]
    public async Task After_a_decline_one_request_a_day_and_silence_after_two_declines()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        int Asked() => w.Gw.Sent.Count(s => s.Type == "hub.access_request");
        async Task DeclineLatest()
        {
            var req = (await w.Hub.GetAsync(w.Dedi.Id, topic.Id, false, default)).Value!.Requests.Single();
            Assert.True((await w.People.DeclineAsync(w.Dedi.Id, topic.Id, req.Id, default)).Success);
        }
        void DayPasses()
        {
            using var db = w.T.Verify();
            foreach (var r in db.HubAccessRequests) { r.CreatedAt = r.CreatedAt.AddDays(-2); r.DecidedAt = r.DecidedAt?.AddDays(-2); }
            db.SaveChanges();
            w.T.Db.ChangeTracker.Clear();
        }

        await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody("first"), default);
        Assert.Equal(1, Asked());
        await DeclineLatest();
        var gate = (await w.People.GateAsync(w.Lina.Id, topic.Id, default)).Value!;
        Assert.NotNull(gate.RetryAfter);
        var tooSoon = await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody("again"), default);
        Assert.Equal("rate_limited", tooSoon.Error);
        Assert.Single(w.T.Verify().HubAccessRequests.Where(r => r.Decision == null || r.Decision == "declined"));

        DayPasses();
        Assert.True((await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody("second"), default)).Success);
        Assert.Equal(2, Asked());
        await DeclineLatest();

        DayPasses();
        var third = await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody("third"), default);
        Assert.Equal("waiting", third.Value!.MyRequest);             // still recorded, still visible to the members…
        Assert.Equal(2, Asked());                                     // …but nobody is pinged a third time
        Assert.Single((await w.Hub.GetAsync(w.Dedi.Id, topic.Id, false, default)).Value!.Requests);
    }

    [Fact]
    public async Task Ask_cancel_ask_pings_the_members_once()
    {
        var w = HubWorld.Make();
        var topic = await w.StartAsync(w.Dedi.Id);
        await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody(null), default);
        await w.People.CancelRequestAsync(w.Lina.Id, topic.Id, default);
        await w.People.RequestAccessAsync(w.Lina.Id, topic.Id, new HubAccessRequestBody(null), default);
        Assert.Single(w.Gw.Sent, s => s.Type == "hub.access_request");
    }

    [Fact]
    public void Gate_and_requests_are_rate_limited_per_person()
    {
        var src = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../src/IPop.Api/Endpoints/HubPeopleEndpoints.cs"));
        foreach (var route in new[] { "/gate\"", "/access\", (Guid id, HubAccessRequestBody", "MapDelete(\"/topics/{id:guid}/access\"" })
        {
            var at = src.IndexOf(route, StringComparison.Ordinal);
            Assert.True(at > 0, route);
            var next = src.IndexOf("g.Map", at, StringComparison.Ordinal);
            Assert.Contains("RequireRateLimiting(AccessRateLimitPolicy)", src[at..(next < 0 ? src.Length : next)]);
        }
    }
}
