using IPop.Application.News;
using IPop.Infrastructure.News;
using Xunit;

namespace IPop.Tests;

/// News home (A2): category tab counts, "Unread only" and exact paging come from the same endpoints the page calls.
public class NewsHomeListTests
{
    private static async Task<Guid> Publish(TestDb t, Guid hr, string type, string title, bool ack = false)
    {
        var r = await new NewsService(t.Verify()).CreateAsync(hr,
            new CreateNewsRequest(type, title, "body", RequiresAcknowledgement: ack, Mode: "publish"), default);
        Assert.True(r.Success, r.Error);
        return r.News!.Id;
    }

    [Fact]
    public async Task Counts_split_by_category_and_unread_and_fold_duka_into_condolence()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1");
        var reader = t.AddUser("R");
        var n1 = await Publish(t, hr.Id, "news", "N1");
        await Publish(t, hr.Id, "news", "N2");
        await Publish(t, hr.Id, "memo", "M1", ack: true);
        await Publish(t, hr.Id, "announcement", "A1");
        await Publish(t, hr.Id, "duka", "C1");
        await new NewsService(t.Verify()).MarkReadAsync(reader.Id, n1, true, default);

        var c = await new NewsService(t.Verify()).GetCountsAsync(reader.Id, default);

        Assert.Equal(5, c.All);
        Assert.Equal(4, c.Unread);
        Assert.Equal(2, c.ByType!["news"]);
        Assert.Equal(1, c.ByType["memo"]);
        Assert.Equal(1, c.ByType["announcement"]);
        Assert.Equal(1, c.ByType["condolence"]);
        Assert.Equal(1, c.UnreadByType!["news"]);
        Assert.Equal(1, c.UnreadByType["memo"]);
        Assert.Equal(c.All, c.ByType.Values.Sum());
        Assert.Equal(c.Unread, c.UnreadByType.Values.Sum());
    }

    [Fact]
    public async Task Category_with_unread_view_pages_exactly_and_matches_the_tab_counts()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1");
        var reader = t.AddUser("R");
        var ids = new List<Guid>();
        for (var i = 0; i < 25; i++) ids.Add(await Publish(t, hr.Id, "memo", $"Memo {i:00}"));
        for (var i = 0; i < 3; i++) await Publish(t, hr.Id, "news", $"News {i}");
        // read 6 memos: 19 memos stay unread
        foreach (var id in ids.Take(6)) await new NewsService(t.Verify()).MarkReadAsync(reader.Id, id, true, default);

        var counts = await new NewsService(t.Verify()).GetCountsAsync(reader.Id, default);
        Assert.Equal(25, counts.ByType!["memo"]);
        Assert.Equal(19, counts.UnreadByType!["memo"]);

        var p1 = await new NewsService(t.Verify()).ListAsync(reader.Id, new NewsListFilter(Type: "memo", View: "unread", Page: 1, PageSize: 20), default);
        var p2 = await new NewsService(t.Verify()).ListAsync(reader.Id, new NewsListFilter(Type: "memo", View: "unread", Page: 2, PageSize: 20), default);
        Assert.Equal(19, p1.TotalCount);
        Assert.Equal(19, p1.Items.Count);
        Assert.Empty(p2.Items);
        Assert.All(p1.Items, x => { Assert.Equal("memo", x.Type); Assert.False(x.IsRead); });

        // all memos (no unread filter): 20 + 5, no overlap, total stays exact
        var a1 = await new NewsService(t.Verify()).ListAsync(reader.Id, new NewsListFilter(Type: "memo", Page: 1, PageSize: 20), default);
        var a2 = await new NewsService(t.Verify()).ListAsync(reader.Id, new NewsListFilter(Type: "memo", Page: 2, PageSize: 20), default);
        Assert.Equal(25, a1.TotalCount);
        Assert.Equal(20, a1.Items.Count);
        Assert.Equal(5, a2.Items.Count);
        Assert.Empty(a1.Items.Select(x => x.Id).Intersect(a2.Items.Select(x => x.Id)));
    }

    [Fact]
    public async Task Required_reading_feed_lists_only_unacknowledged_posts_with_their_content_version()
    {
        using var t = new TestDb();
        var hr = t.AddHr("HR1");
        var reader = t.AddUser("R");
        var a = await Publish(t, hr.Id, "memo", "Memo A", ack: true);
        var b = await Publish(t, hr.Id, "memo", "Memo B", ack: true);
        await Publish(t, hr.Id, "memo", "No ack needed");

        var before = await new NewsService(t.Verify()).ListAsync(reader.Id, new NewsListFilter(RequiresAckOnly: true), default);
        Assert.Equal(2, before.TotalCount);
        var memoA = before.Items.Single(x => x.Id == a);
        Assert.True(memoA.ContentVersion > 0);

        // Acknowledging needs the version the reader saw; a stale version is refused.
        Assert.Equal("post_content_conflict", (await new NewsService(t.Verify()).AcknowledgeAsync(reader.Id, a, default, memoA.ContentVersion + 1)).Error);
        Assert.True((await new NewsService(t.Verify()).AcknowledgeAsync(reader.Id, a, default, memoA.ContentVersion)).Success);

        var after = await new NewsService(t.Verify()).ListAsync(reader.Id, new NewsListFilter(RequiresAckOnly: true), default);
        Assert.Equal([b], after.Items.Select(x => x.Id));
        Assert.Equal(1, (await new NewsService(t.Verify()).GetCountsAsync(reader.Id, default)).NeedsAck);
    }
}
