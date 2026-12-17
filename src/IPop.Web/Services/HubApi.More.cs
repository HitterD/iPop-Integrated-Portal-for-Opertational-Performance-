using IPop.Application.Chat;
using System.Net.Http.Json;
using IPop.Application.Hub;

namespace IPop.Web.Services;

/// /api/hub resolution, people, access requests, and "Share to Chat" (BIGIS 68).
public sealed partial class HubApi
{
    // ── Resolution ──
    public Task<HubCall<HubTopicDto>> AddPointAsync(Guid id, HubPointRequest req, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/resolution", req, ct);

    public Task<HubCall<HubTopicDto>> EditPointAsync(Guid id, Guid pointId, HubPointRequest req, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Put, $"/api/hub/topics/{id}/resolution/{pointId}", req, ct);

    public Task<HubCall<HubTopicDto>> RemovePointAsync(Guid id, Guid pointId, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Delete, $"/api/hub/topics/{id}/resolution/{pointId}", null, ct);

    public Task<HubCall<HubTopicDto>> RestoreAsync(Guid id, Guid changeId, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/resolution/history/{changeId}/restore", null, ct);

    public Task<HubCall<bool>> EditingAsync(Guid id, Guid pointId, bool editing, CancellationToken ct = default) =>
        SendAsync<bool>(HttpMethod.Post, $"/api/hub/topics/{id}/resolution/{pointId}/editing?editing={(editing ? 1 : 0)}", null, ct);

    public Task<HubCall<HubTopicDto>> CreateTaskAsync(Guid id, Guid pointId, Guid projectId, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/resolution/{pointId}/task", new HubTaskRequest(projectId), ct);

    public Task<HubCall<HubTopicDto>> AgreeAsync(Guid id, bool on, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/agree?on={(on ? 1 : 0)}", null, ct);

    public Task<HubCall<HubTopicDto>> SolveAsync(Guid id, HubSolveRequest req, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/solve", req, ct);

    public Task<HubCall<HubTopicDto>> UndoSolveAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/solve/undo", null, ct);

    public Task<HubCall<HubTopicDto>> ReopenAsync(Guid id, string reason, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/reopen", new HubReopenRequest(reason), ct);

    public Task<HubCall<List<HubProjectOptionDto>>> ProjectsAsync(CancellationToken ct = default) =>
        GetAsync<List<HubProjectOptionDto>>("/api/hub/projects", ct);

    // ── People ──
    public Task<HubCall<HubDirectoryDto>> DirectoryAsync(string q, CancellationToken ct = default) =>
        GetAsync<HubDirectoryDto>($"/api/hub/directory?q={Uri.EscapeDataString(q)}", ct);

    public Task<HubCall<List<HubPersonDto>>> DepartmentPeopleAsync(Guid deptId, CancellationToken ct = default) =>
        GetAsync<List<HubPersonDto>>($"/api/hub/departments/{deptId}/people", ct);

    public Task<HubCall<List<HubPersonDto>>> SuggestedPeopleAsync(CancellationToken ct = default) =>
        GetAsync<List<HubPersonDto>>("/api/hub/people/suggested", ct);

    /// Direct chats of mine as room id → the other person's user id (avatars in "Share to Chat" by id).
    public async Task<Dictionary<Guid, Guid>> DmRecipientsAsync(IEnumerable<Guid> roomIds, CancellationToken ct = default)
    {
        var ids = roomIds.Distinct().ToList();
        if (ids.Count == 0) return [];
        var r = await SendAsync<Dictionary<Guid, Guid>>(HttpMethod.Post, "/api/hub/people/dm-recipients", new HubRoomIdsRequest(ids), ct);
        return r.Ok && r.Value is { } v ? v : [];
    }

    public Task<HubCall<HubTopicDto>> AddMembersAsync(Guid id, IReadOnlyList<Guid> people, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/members", new AddHubMembersRequest(people), ct);

    public Task<HubCall<bool>> LeaveAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<bool>(HttpMethod.Post, $"/api/hub/topics/{id}/leave", null, ct);

    public Task<HubCall<HubTopicDto>> RemoveMemberAsync(Guid id, Guid userId, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Delete, $"/api/hub/topics/{id}/members/{userId}", null, ct);

    // ── Shared link: gate + access requests ──
    public Task<HubCall<HubGateDto>> GateAsync(Guid id, CancellationToken ct = default) =>
        GetGateAsync($"/api/hub/topics/{id}/gate", ct);

    public Task<HubCall<HubGateDto>> RequestAccessAsync(Guid id, string? reason, CancellationToken ct = default) =>
        SendAsync<HubGateDto>(HttpMethod.Post, $"/api/hub/topics/{id}/access", new HubAccessRequestBody(reason), ct);

    public Task<HubCall<HubGateDto>> CancelRequestAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<HubGateDto>(HttpMethod.Delete, $"/api/hub/topics/{id}/access", null, ct);

    public Task<HubCall<HubTopicDto>> LetInAsync(Guid id, Guid requestId, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/access/{requestId}/let-in", null, ct);

    public Task<HubCall<HubTopicDto>> DeclineAsync(Guid id, Guid requestId, CancellationToken ct = default) =>
        SendAsync<HubTopicDto>(HttpMethod.Post, $"/api/hub/topics/{id}/access/{requestId}/decline", null, ct);

    private async Task<HubCall<HubGateDto>> GetGateAsync(string url, CancellationToken ct)
    {
        var r = await auth.GetResultAsync<HubGateDto>(url, ct);
        return r.Status switch
        {
            GetStatus.Ok => new(true, r.Value),
            GetStatus.NotFound => HubCall<HubGateDto>.Fail("gone", "This link doesn't lead to a topic any more."),
            GetStatus.Unreachable => HubCall<HubGateDto>.Fail("unreachable", "iPop can't be reached right now. Try again in a moment."),
            _ => HubCall<HubGateDto>.Fail("failed", "Something went wrong. Try again."),
        };
    }

    // ── Share to Chat: a plain link message (no preview card, so nothing of the topic shows to non-members) ──
    public async Task<List<RoomListDto>> ChatRoomsAsync(string? q, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(q) && q.Trim().Length >= 2)
            return (await auth.GetResultAsync<PagedResult<RoomListDto>>($"/api/chat/rooms/search?q={Uri.EscapeDataString(q.Trim())}", ct)).Value?.Items.ToList() ?? [];
        var groups = (await auth.GetResultAsync<PagedResult<RoomListDto>>("/api/chat/rooms?tab=groups&pageSize=15", ct)).Value?.Items ?? [];
        var direct = (await auth.GetResultAsync<PagedResult<RoomListDto>>("/api/chat/rooms?tab=direct&pageSize=15", ct)).Value?.Items ?? [];
        return groups.Concat(direct).OrderByDescending(r => r.LastMessageAt).Take(20).ToList();
    }

    /// The direct chat with someone (made if it doesn't exist yet), for "Share to Chat" to a person.
    public async Task<Guid?> DirectRoomAsync(Guid personId, CancellationToken ct = default)
    {
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Post, "/api/chat/rooms/dm", new { RecipientId = personId }, ct);
            if (!res.IsSuccessStatusCode) return null;
            return (await res.Content.ReadFromJsonAsync<ChatRoomDto>(cancellationToken: ct))?.Id;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return null; }
    }

    public async Task<bool> ShareToChatAsync(Guid roomId, string text, CancellationToken ct = default)
    {
        try
        {
            using var res = await auth.SendAsync(HttpMethod.Post, $"/api/chat/rooms/{roomId}/messages",
                new { Content = text, IdempotencyKey = Guid.NewGuid(), ReplyToId = (Guid?)null, Type = (string?)null, RoomId = roomId, LinkPreviewOff = true }, ct);
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
    }
}
