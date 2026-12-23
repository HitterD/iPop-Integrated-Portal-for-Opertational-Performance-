using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// Popups, the queue and Action Center toasts follow what happened to a notification elsewhere (read, snoozed, Done,
/// deleted). Pure rules of src/IPop.Notifier/Core/PopupSync.cs.
public sealed class NotifierPopupSyncTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 8, 0, 0, DateTimeKind.Utc);
    private const string Room = "11111111-2222-4333-8444-555555555555";

    private static SyncRow Row(Guid id, int minutesAgo = 0, string? url = null, DateTime? snoozedUntil = null) =>
        new(id, url, Now.AddMinutes(-minutesAgo), snoozedUntil);

    private static SyncKey Key(Guid id, int minutesAgo = 0) => new(id, null, Now.AddMinutes(-minutesAgo));

    /// A fake inbox: one list per status, paged by <paramref name="size"/>; a null list = the request failed.
    private sealed class Inbox(int size = 100)
    {
        public List<SyncRow>? Unread = [], Snoozed = [], Done = [];
        public HashSet<Guid>? Existing = [];
        public List<string> Calls = [];

        public Task<IReadOnlyDictionary<SyncKey, SyncAnswer>?> Read(IEnumerable<SyncKey> keys, SyncKey[]? deletedOnly = null, SyncKey[]? tellDone = null,
            SyncKey[]? snoozedOnly = null) =>
            PopupSync.ReadAsync([.. keys], new HashSet<SyncKey>(deletedOnly ?? []), new HashSet<SyncKey>(tellDone ?? []),
                (status, page) =>
                {
                    Calls.Add($"{status}:{page}");
                    var all = status == "unread" ? Unread : status == "snoozed" ? Snoozed : Done;
                    return Task.FromResult(all is null ? null : new SyncPage([.. all.Skip((page - 1) * size).Take(size)], all.Count > page * size));
                },
                ids => { Calls.Add("existing:" + ids.Count); return Task.FromResult<IReadOnlyCollection<Guid>?>(Existing is null ? null : [.. ids.Where(Existing.Contains)]); },
                new HashSet<SyncKey>(snoozedOnly ?? []));
    }

    [Fact]
    public async Task Unread_stays_open_with_one_request()
    {
        var id = Guid.NewGuid();
        var inbox = new Inbox { Unread = [Row(id)] };
        var answers = await inbox.Read([Key(id)]);
        Assert.Equal(ServerState.Open, answers![Key(id)].State);
        Assert.Equal(["unread:1"], inbox.Calls);
    }

    [Fact]
    public async Task Read_snoozed_and_deleted_are_told_apart()
    {
        Guid read = Guid.NewGuid(), snoozed = Guid.NewGuid(), deleted = Guid.NewGuid();
        var until = Now.AddHours(1);
        var inbox = new Inbox { Snoozed = [Row(snoozed, snoozedUntil: until)], Existing = [read, snoozed] };
        var answers = (await inbox.Read([Key(read), Key(snoozed), Key(deleted)]))!;
        Assert.Equal(ServerState.Read, answers[Key(read)].State);
        Assert.Equal(new SyncAnswer(ServerState.Snoozed, until), answers[Key(snoozed)]);
        Assert.Equal(ServerState.Deleted, answers[Key(deleted)].State);
    }

    [Fact]
    public async Task Done_is_looked_up_only_when_it_matters()
    {
        var id = Guid.NewGuid();
        var inbox = new Inbox { Done = [Row(id)], Existing = [id] };
        Assert.Equal(ServerState.Read, (await inbox.Read([Key(id)]))![Key(id)].State);
        Assert.DoesNotContain("done:1", inbox.Calls);
        Assert.Equal(ServerState.Done, (await inbox.Read([Key(id)], tellDone: [Key(id)]))![Key(id)].State);
    }

    [Fact]
    public async Task A_failed_list_answers_nothing()
    {
        var id = Guid.NewGuid();
        Assert.Null(await new Inbox { Unread = null }.Read([Key(id)]));
        Assert.Null(await new Inbox { Snoozed = null, Existing = [id] }.Read([Key(id)]));
    }

    [Fact]
    public async Task Without_the_existing_check_a_missing_row_is_only_read_and_a_manual_one_unknown()
    {
        Guid auto = Guid.NewGuid(), manual = Guid.NewGuid();
        var inbox = new Inbox { Existing = null };
        var answers = (await inbox.Read([Key(auto), Key(manual)], deletedOnly: [Key(manual)]))!;
        Assert.Equal(ServerState.Read, answers[Key(auto)].State);
        Assert.False(answers.ContainsKey(Key(manual)));
    }

    [Fact]
    public async Task A_manual_window_is_only_asked_whether_it_still_exists()
    {
        var id = Guid.NewGuid();
        var inbox = new Inbox();
        Assert.Equal(ServerState.Deleted, (await inbox.Read([Key(id)], deletedOnly: [Key(id)]))![Key(id)].State);
        Assert.Equal(["existing:1"], inbox.Calls);
    }

    [Fact]
    public async Task Older_rows_are_found_on_later_pages()
    {
        var old = Guid.NewGuid();
        var inbox = new Inbox(size: 2) { Unread = [Row(Guid.NewGuid(), 1), Row(Guid.NewGuid(), 2), Row(old, 3)] };
        Assert.Equal(ServerState.Open, (await inbox.Read([Key(old, 3)]))![Key(old, 3)].State);
        Assert.Equal(["unread:1", "unread:2"], inbox.Calls);
    }

    [Fact]
    public async Task Paging_stops_once_the_list_is_older_than_the_item()
    {
        var gone = Guid.NewGuid();
        const int threeDays = 3 * 24 * 60;
        var inbox = new Inbox(size: 1) { Unread = [Row(Guid.NewGuid(), threeDays), Row(Guid.NewGuid(), threeDays + 1)] };
        Assert.Equal(ServerState.Deleted, (await inbox.Read([Key(gone)]))![Key(gone)].State);
        Assert.Equal(1, inbox.Calls.Count(c => c.StartsWith("unread:")));
    }

    [Fact]
    public async Task A_list_longer_than_the_page_limit_leaves_the_item_unknown()
    {
        var id = Guid.NewGuid();
        var inbox = new Inbox(size: 1) { Unread = [.. Enumerable.Range(0, PopupSync.MaxPages + 5).Select(_ => Row(Guid.NewGuid()))] };
        Assert.False((await inbox.Read([Key(id)]))!.ContainsKey(Key(id)));
    }

    [Fact]
    public async Task A_live_chat_card_is_matched_by_its_room()
    {
        var key = new SyncKey(null, Room, Now);
        var inbox = new Inbox { Unread = [Row(Guid.NewGuid(), url: "/chat/" + Room.ToUpperInvariant())] };
        Assert.Equal(ServerState.Open, (await inbox.Read([key]))![key].State);
        inbox.Unread = [];
        Assert.Equal(ServerState.Read, (await inbox.Read([key]))![key].State);
    }

    [Theory]
    [InlineData(ServerState.Read)]
    [InlineData(ServerState.Done)]
    [InlineData(ServerState.Snoozed)]
    [InlineData(ServerState.Deleted)]
    public void An_automatic_popup_follows_the_server(ServerState state) => Assert.True(PopupSync.Closes(state));

    [Theory]
    [InlineData(ServerState.Open)]
    [InlineData(ServerState.Unknown)]
    public void Unread_or_unknown_never_closes(ServerState state) => Assert.False(PopupSync.Closes(state));

    [Theory]
    [InlineData(ServerState.Read, false)]
    [InlineData(ServerState.Done, false)]
    [InlineData(ServerState.Snoozed, false)]
    [InlineData(ServerState.Deleted, true)]
    public void A_manual_popup_closes_only_when_deleted(ServerState state, bool closes) =>
        Assert.Equal(closes, PopupSync.Closes(state, manual: true));

    [Fact]
    public void A_popup_being_replied_to_stays() => Assert.False(PopupSync.Closes(ServerState.Deleted, busy: true));

    [Theory]
    [InlineData(ServerState.Read, false)]
    [InlineData(ServerState.Done, true)]
    [InlineData(ServerState.Snoozed, true)]
    [InlineData(ServerState.Deleted, true)]
    public void An_emergency_does_not_leave_just_because_it_was_marked_read(ServerState state, bool closes) =>
        Assert.Equal(closes, PopupSync.Closes(state, emergency: true));

    [Theory]
    [InlineData(ServerState.Read, false)]
    [InlineData(ServerState.Snoozed, false)]
    [InlineData(ServerState.Done, true)]
    [InlineData(ServerState.Deleted, true)]
    public void After_its_own_action_a_popup_is_left_to_finish(ServerState state, bool closes) =>
        Assert.Equal(closes, PopupSync.Closes(state, acted: true));

    [Theory]
    [InlineData(ServerState.Read, false)]
    [InlineData(ServerState.Done, true)]
    [InlineData(ServerState.Snoozed, true)]
    [InlineData(ServerState.Deleted, true)]
    public void A_popup_back_from_a_snooze_does_not_leave_for_being_read(ServerState state, bool closes) =>
        Assert.Equal(closes, PopupSync.Closes(state, again: true));

    [Fact]
    public async Task A_window_back_from_a_snooze_learns_about_done()
    {
        // The window is kept on Read, so it must be told apart from Done (SyncKeys puts it in tellDone).
        Assert.True(PopupSync.DoneMatters(again: true));
        Assert.True(PopupSync.DoneMatters(acted: true));
        Assert.True(PopupSync.DoneMatters(emergency: true));
        Assert.False(PopupSync.DoneMatters());

        var id = Guid.NewGuid();
        var inbox = new Inbox { Done = [Row(id)], Existing = [id] };
        var answer = (await inbox.Read([Key(id)], tellDone: PopupSync.DoneMatters(again: true) ? [Key(id)] : []))![Key(id)];
        Assert.True(PopupSync.Closes(answer.State, again: true));
    }

    [Theory]
    [InlineData(ServerState.Read, 3600, true)]
    [InlineData(ServerState.Read, 61, true)]
    [InlineData(ServerState.Read, 59, false)]
    [InlineData(ServerState.Read, -30, false)]
    [InlineData(ServerState.Snoozed, 3600, false)]
    [InlineData(ServerState.Unknown, 3600, false)]
    public void A_snooze_taken_off_elsewhere_is_not_due_any_more(ServerState state, int secondsLeft, bool unsnoozed) =>
        Assert.Equal(unsnoozed, PopupSync.Unsnoozed(state, Now.AddSeconds(secondsLeft), Now));

    [Fact]
    public async Task A_popup_read_elsewhere_is_only_asked_whether_it_was_snoozed_since()
    {
        var id = Guid.NewGuid();
        var inbox = new Inbox { Existing = [id] };
        var watched = await inbox.Read([Key(id)], snoozedOnly: [Key(id)]);
        Assert.Empty(watched!);
        Assert.Equal(["snoozed:1"], inbox.Calls);

        var until = Now.AddHours(1);
        inbox.Snoozed = [Row(id, snoozedUntil: until)];
        Assert.Equal(new SyncAnswer(ServerState.Snoozed, until), (await inbox.Read([Key(id)], snoozedOnly: [Key(id)]))![Key(id)]);
    }

    [Fact]
    public void The_read_watch_keeps_a_day_and_the_newest()
    {
        var watch = new ReadWatch<string>(max: 2);
        watch.Add("a", Now);
        watch.Add("b", Now);
        watch.Add("c", Now.AddHours(1));
        Assert.Equal(["b", "c"], watch.Items);
        watch.Expire(Now.AddHours(24.5));
        Assert.Equal(["c"], watch.Items);
        watch.Remove(watch.Items.Single());
        Assert.Empty(watch.Items);
    }

    [Fact]
    public void The_wait_after_a_change_is_between_one_and_three_seconds()
    {
        var random = new Random(1);
        var waits = Enumerable.Range(0, 500).Select(_ => PopupSync.ChangedDelayMs(random)).ToList();
        Assert.All(waits, ms => Assert.InRange(ms, 1000, 2999));
        Assert.True(waits.Distinct().Count() > 100);
    }

    [Fact]
    public void A_made_up_id_closes_only_after_its_row_was_seen()
    {
        Assert.False(PopupSync.Closes(ServerState.Read, madeUpId: true));
        Assert.True(PopupSync.Closes(ServerState.Read, madeUpId: true, seenOpen: true));
    }

    [Fact]
    public void A_grouped_toast_leaves_when_every_item_in_it_is_dealt_with()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var toast = new ToastRecord { Tag = "n1", Ids = [a, b], At = Now };
        var answers = new Dictionary<SyncKey, SyncAnswer> { [new(a, null, Now)] = new(ServerState.Read), [new(b, null, Now)] = new(ServerState.Open) };
        Assert.False(toast.GoneBy(answers));
        answers[new(b, null, Now)] = new(ServerState.Deleted);
        Assert.True(toast.GoneBy(answers));
        Assert.False(toast.GoneBy(new Dictionary<SyncKey, SyncAnswer>()));
    }

    [Fact]
    public void A_chat_toast_needs_its_row_seen_first()
    {
        var toast = new ToastRecord { Tag = "chat:" + Room, Room = Room, At = Now };
        var key = new SyncKey(null, Room, Now);
        var read = new Dictionary<SyncKey, SyncAnswer> { [key] = new(ServerState.Read) };
        Assert.False(toast.GoneBy(read));
        Assert.False(toast.GoneBy(new Dictionary<SyncKey, SyncAnswer> { [key] = new(ServerState.Open) }));
        Assert.True(toast.GoneBy(read));
    }

    [Fact]
    public void Toast_records_are_replaced_by_tag_and_expire()
    {
        var list = new List<ToastRecord>();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        ToastRecord.Remember(list, new() { Tag = "t1", Group = "idesk", Ids = [a], At = Now });
        ToastRecord.Remember(list, new() { Tag = "t1", Group = "idesk", Ids = [b], At = Now });
        Assert.Equal([b], Assert.Single(list).Ids);
        ToastRecord.Expire(list, Now.AddDays(4));
        Assert.Empty(list);
    }
}
