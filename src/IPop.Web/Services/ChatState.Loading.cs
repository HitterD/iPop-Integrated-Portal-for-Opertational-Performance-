using IPop.Application.Chat;
using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Web.Services;

/// Why a chat read did not produce data. Kept apart from the data itself so the page can tell
/// "still loading", "really empty" and "failed" from one another instead of showing a skeleton
/// forever or a false "No conversations yet".
public enum ChatLoadError
{
    None,
    /// Network, timeout, 5xx or an unexpected answer: worth a Retry.
    Unavailable,
    /// 403/404: the room was deleted or the user is no longer a member. Retrying will not help.
    Gone,
}

// Room-list / room-open / history error state and the retry entry points. The fetches
// themselves live in ChatState.cs (Room Operations); this part owns the bookkeeping.
public partial class ChatState
{
    /// The last room-list fetch (initial, search, or a further page) failed. Lists already on
    /// screen are kept; when nothing is on screen the page shows this instead of a skeleton.
    public ChatLoadError RoomsError { get; private set; }

    /// Opening (or refreshing) the active room failed. Unavailable with history on screen is
    /// a banner; Unavailable with nothing on screen replaces the skeleton; Gone means the room
    /// details/history were dropped and the pane should say the conversation is unavailable.
    public ChatLoadError RoomError { get; private set; }

    /// The last "load older messages" request failed. The paging cursor did not move, so
    /// RetryOlderMessagesAsync asks for the same page again.
    public ChatLoadError OlderError { get; private set; }

    /// Bumped whenever the active room changes or its load restarts. A response only lands if
    /// the generation it started under is still current, so a slow answer for room A (or for a
    /// superseded attempt at the same room) can never paint over room B.
    private int _roomGen;

    /// Same idea for the room lists: the newest LoadRooms/Search call wins.
    private int _roomsGen;
    /// Separate from _roomsGen: a search and a full-list load no longer write the same lists.
    private int _searchGen;

    // ---- History pages ----

    /// Page 1 requests are numbered: an open and a reload can be in flight together, and the older one's answer
    /// (or failure) must not land on top of the newer one's.
    private long _page1Requested, _page1Applied;

    /// The list page 1 was last merged into. A list painted from the room cache is another instance: its rows have
    /// not been read from the server in this visit, so page 1 replaces them.
    private List<MessageDto>? _serverList;

    /// A room opened before the hub was up (e.g. /chat/{room} straight from a push notification) has history older
    /// than the hub subscription: subscribe, then read page 1 again, or a message sent in between never shows.
    private async Task CatchUpOpenRoomAsync()
    {
        if (ActiveRoomId is not { } roomId) return;
        await _hub!.InvokeAsync("JoinRoom", roomId);
        await LoadMessagesAsync(1);
    }

    public Task LoadMessagesAsync(int page, CancellationToken ct = default)
        => ActiveRoomId is { } roomId ? LoadMessagesCoreAsync(roomId, page, _roomGen, ct) : Task.CompletedTask;

    private async Task LoadMessagesCoreAsync(Guid roomId, int page, int gen, CancellationToken ct)
    {
        var request = page == 1 ? ++_page1Requested : 0;
        var heldAtRequest = page == 1 ? ActiveMessages.Select(m => m.Id).ToHashSet() : [];
        GetResult<PagedResult<MessageDto>> res;
        try { res = await _auth.GetResultAsync<PagedResult<MessageDto>>(MessagesUrl(roomId, page), ct); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested || !IsCurrent(roomId, gen)) return;
        if (res.IsGone) { HandleRoomGone(roomId, definitive: false); return; }
        if (page == 1 && request < _page1Applied) return;
        if (res is not { IsOk: true, Value: { Items: not null } result })
        {
            // History already on screen stays; MessagePage/HasOlder are untouched.
            // Live messages now pile up after whatever this reload should have filled: older rows stop being trusted.
            if (page == 1) _serverList = null;
            SetPartFailed(details: false, failed: true);
            IsLoadingMessages = false;
            StateChanged?.Invoke();
            return;
        }
        if (page == 1)
        {
            _page1Applied = request;
            MergeLatestPage(roomId, result, heldAtRequest);
        }
        else
        {
            // Offset pages shift as messages arrive; never let a re-served row duplicate an @key.
            var known = ActiveMessages.Select(m => m.Id).ToHashSet();
            ActiveMessages.InsertRange(0, result.Items.Where(m => known.Add(m.Id)));
            MessagePage = page;
            HasOlderMessages = page * result.PageSize < result.TotalCount;
        }
        IsLoadingMessages = false;
        SetPartFailed(details: false, failed: false);
        StateChanged?.Invoke();
        // Group bubbles show reader avatars; the page payload only carries counts.
        // (OpenRoomAsync fetches the room alongside page 1 and refreshes once both land.)
        if (ActiveRoom is { Type: "group" } && _openingRoomId != roomId) _ = RefreshGroupReadCountsAsync(roomId, immediate: true);
    }

    /// The server decides the rows inside page 1's range (edits, deletions). Kept besides them: rows that arrived
    /// while the request was on its way, and older rows already loaded (scrolled up, ?jump=) as long as they still
    /// join up with the page. Unconfirmed sends come back from the outbox, never silently dropped.
    private void MergeLatestPage(Guid roomId, PagedResult<MessageDto> page, HashSet<Guid> heldAtRequest)
    {
        var items = page.Items.ToList();
        var ids = items.Select(m => m.Id).ToHashSet();
        var current = ActiveMessages.Where(m => !_outbox.ContainsKey(m.Id)).ToList();
        for (var i = 0; i < items.Count; i++)
            if (current.FirstOrDefault(m => m.Id == items[i].Id) is { } mine && IsAhead(mine, items[i])) items[i] = mine;

        var first = items.MinBy(m => m.CreatedAt);
        var oldest = first?.CreatedAt ?? DateTime.MinValue;
        var arrived = current.Where(m => !heldAtRequest.Contains(m.Id) && !ids.Contains(m.Id) && m.CreatedAt > oldest).ToList();
        // Older rows join up only if the page reaches back to a row already held. Sharing a newer one (a live message past
        // a gap) is not enough: they would leave a hole "load older" cannot fill. And with nothing beyond this page on
        // the server (history cleared), there is nothing older to keep.
        var older = ReferenceEquals(ActiveMessages, _serverList) && page.TotalCount > items.Count
            && first is not null && heldAtRequest.Contains(first.Id)
            ? current.Where(m => m.CreatedAt <= oldest && !ids.Contains(m.Id)).ToList()
            : [];

        var latest = arrived.Count == 0 ? items : items.Concat(arrived).OrderBy(m => m.CreatedAt).ToList();
        ActiveMessages = _serverList = ReconcileOptimisticHistory(roomId, [.. older, .. latest]);
        if (older.Count > 0) return;   // the paging position stays where the older rows put it
        MessagePage = 1;
        HasOlderMessages = page.PageSize < page.TotalCount;
    }

    /// A delete or edit the hub delivered while the page was on its way beats the page's older copy of the row.
    private static bool IsAhead(MessageDto mine, MessageDto server) =>
        !server.IsDeleted && (mine.IsDeleted || (mine.EditedAt ?? default) > (server.EditedAt ?? default));

    public async Task RetryRoomsAsync()
    {
        await LoadRoomsAsync();
        if (RoomSearchResults is not null && _roomSearch.Length > 0) await SearchRoomsAsync(_roomSearch);
    }

    /// Re-runs the active room's details + page 1. OpenRoomAsync returns early for the room that
    /// is already open, so retry has its own entry point with a fresh CancellationTokenSource.
    /// History already on screen stays put while the retry runs.
    public async Task RetryActiveRoomAsync()
    {
        if (ActiveRoomId is not { } roomId || roomId == _openingRoomId) return;
        _openingRoomId = roomId;
        _openCts?.Cancel();
        _openCts?.Dispose();
        var cts = new CancellationTokenSource();
        _openCts = cts;
        ResetRoomLoadState();
        var gen = _roomGen;
        IsLoadingMessages = ActiveMessages.Count == 0;
        StateChanged?.Invoke();
        await LoadOpenedRoomAsync(roomId, cts, gen);
    }

    public Task RetryOlderMessagesAsync()
    {
        if (OlderError == ChatLoadError.None) return LoadOlderMessagesAsync();
        OlderError = ChatLoadError.None;
        StateChanged?.Invoke();
        return LoadOlderMessagesAsync();
    }

    private void ResetRoomLoadState()
    {
        _roomGen++;
        _detailsFailed = _historyFailed = false;
        RoomError = ChatLoadError.None;
        OlderError = ChatLoadError.None;
    }

    // The room's details and its page 1 load independently (in parallel on open, and one at a
    // time from hub events / reconnect). Each records its own last outcome, so one side
    // succeeding never hides the other side's failure; RoomError is Unavailable while either
    // is failed. Gone overrides both and is only cleared by opening or retrying.
    private bool _detailsFailed, _historyFailed;

    private void SetPartFailed(bool details, bool failed)
    {
        if (details) _detailsFailed = failed; else _historyFailed = failed;
        if (RoomError == ChatLoadError.Gone) return;
        RoomError = _detailsFailed || _historyFailed ? ChatLoadError.Unavailable : ChatLoadError.None;
    }

    internal static ChatLoadError Classify(GetStatus status) => status switch
    {
        GetStatus.Ok => ChatLoadError.None,
        GetStatus.Forbidden or GetStatus.NotFound => ChatLoadError.Gone,
        _ => ChatLoadError.Unavailable,
    };

    /// Raised once a room is confirmed gone (403/404), after ChatState dropped its own caches.
    /// Owners of other per-room state (outbox / pending-send snapshot, composer text) clear
    /// theirs here so nothing for a room the user may no longer see survives in memory/storage.
    public event Action<Guid>? RoomGone;

    /// The server says this user cannot see the room (deleted, removed, never a member).
    /// Drop every cached trace of it so nothing unauthorized is painted from memory, take it
    /// out of the lists, and (if it is the open room) blank the pane behind a Gone state.
    /// `definitive` = the answer came from the room endpoint, which is the membership check;
    /// only then is the stored draft removed too (same as removedFromRoom).
    private void HandleRoomGone(Guid roomId, bool definitive)
    {
        ForgetRoom(roomId);
        _failedVoices.RemoveAll(v => v.RoomId == roomId);
        if (definitive && _drafts is not null) _ = _drafts.RemoveAsync(roomId); // swallows its own failures
        var listChanged = DirectRooms.RemoveAll(r => r.Id == roomId) > 0;
        listChanged |= GroupRooms.RemoveAll(r => r.Id == roomId) > 0;
        listChanged |= ArchivedRooms.RemoveAll(r => r.Id == roomId) > 0;
        _mentionFlags.Remove(roomId);
        if (roomId == ActiveRoomId)
        {
            _roomGen++;
            _openCts?.Cancel();
            ActiveRoom = null;
            ActiveMessages = [];
            MessagePage = 1;
            HasOlderMessages = false;
            IsLoadingMessages = false;
            RoomError = ChatLoadError.Gone;
            OlderError = ChatLoadError.None;
            _fresh.Clear();
            foreach (var t in _typingCts.Values) { t.Cancel(); t.Dispose(); }
            _typingCts.Clear();
            TypingUsers.Clear();
        }
        if (listChanged) RoomListChanged?.Invoke();
        if (definitive) RoomGone?.Invoke(roomId);
        StateChanged?.Invoke();
    }

    private bool IsCurrent(Guid roomId, int gen) => gen == _roomGen && roomId == ActiveRoomId;

    private string MessagesUrl(Guid roomId, int page) => $"/api/chat/rooms/{roomId}/messages?page={page}&pageSize=50";

    public event Action<IPop.Application.Chat.AttachmentDto>? AttachmentMetadataUpdated;

    /// Merges newly extracted/backfilled video metadata into active messages (immutably) and notifies listeners.
    public void UpdateAttachmentMetadata(IPop.Application.Chat.AttachmentDto updated)
    {
        var changed = false;
        for (var i = 0; i < ActiveMessages.Count; i++)
        {
            var m = ActiveMessages[i];
            if (m.Attachments.Count == 0) continue;
            var idx = -1;
            for (var j = 0; j < m.Attachments.Count; j++)
            {
                if (m.Attachments[j].Id == updated.Id) { idx = j; break; }
            }
            if (idx < 0) continue;
            var cur = m.Attachments[idx];
            var merged = cur with
            {
                ThumbnailUrl = cur.ThumbnailUrl ?? updated.ThumbnailUrl,
                Width = cur.Width ?? updated.Width,
                Height = cur.Height ?? updated.Height,
                DurationSeconds = cur.DurationSeconds ?? updated.DurationSeconds
            };
            if (merged == cur) continue;
            var copy = m.Attachments.ToList();
            copy[idx] = merged;
            ActiveMessages[i] = m with { Attachments = copy };
            changed = true;
        }
        AttachmentMetadataUpdated?.Invoke(updated);
        if (changed) StateChanged?.Invoke();
    }
}
