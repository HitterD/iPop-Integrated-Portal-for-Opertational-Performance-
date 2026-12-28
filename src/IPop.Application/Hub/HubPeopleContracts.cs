namespace IPop.Application.Hub;

/// Who is in a private topic (BIGIS 68): every member can invite (people, or a whole department after a confirm),
/// members can leave, the starter can remove people. Someone with a shared link but not in the topic only sees
/// <see cref="HubGateDto"/> and can ask to join; any member can let them in or decline.
public sealed record HubDepartmentDto(Guid Id, string Name, int Count);

public sealed record HubDirectoryDto(IReadOnlyList<HubPersonDto> People, IReadOnlyList<HubDepartmentDto> Departments);

/// What a non-member sees of a private topic: who started it and how many are in it. Never the title or content.
/// RetryAfter: after a decline, the earliest time a new request is accepted (one a day).
public sealed record HubGateDto(bool Member, HubPersonDto StartedBy, int People, string? MyRequest, DateTime? RequestedAt, DateTime? RetryAfter = null);

public sealed record HubAccessRequestDto(Guid Id, HubPersonDto Person, string? Reason, DateTime CreatedAt);

public sealed record AddHubMembersRequest(IReadOnlyList<Guid>? People);
public sealed record HubRoomIdsRequest(IReadOnlyList<Guid>? RoomIds);
public sealed record HubAccessRequestBody(string? Reason);

public interface IHubPeopleService
{
    /// People and departments for the invite / mention pickers (name contains q, at least 2 letters).
    Task<HubDirectoryDto> DirectoryAsync(Guid me, string? q, CancellationToken ct);
    /// Active people of one department, for "@Finance = everyone in Finance" (the client confirms the count).
    Task<IReadOnlyList<HubPersonDto>> DepartmentPeopleAsync(Guid departmentId, CancellationToken ct);
    Task<IReadOnlyList<HubPersonDto>> SuggestedAsync(Guid me, CancellationToken ct);
    /// Direct chats of mine (room id → the other person's user id), so "Share to Chat" can draw their avatar by id.
    /// Only rooms I am in; the other person's NIK never reaches the client.
    Task<IReadOnlyDictionary<Guid, Guid>> DmRecipientsAsync(Guid me, IReadOnlyCollection<Guid> roomIds, CancellationToken ct);
    Task<HubResult<HubTopicDto>> AddMembersAsync(Guid me, Guid topicId, AddHubMembersRequest req, CancellationToken ct);
    Task<HubResult<bool>> LeaveAsync(Guid me, Guid topicId, CancellationToken ct);
    Task<HubResult<HubTopicDto>> RemoveAsync(Guid me, Guid topicId, Guid userId, CancellationToken ct);
    Task<HubResult<HubGateDto>> GateAsync(Guid me, Guid topicId, CancellationToken ct);
    Task<HubResult<HubGateDto>> RequestAccessAsync(Guid me, Guid topicId, HubAccessRequestBody req, CancellationToken ct);
    Task<HubResult<HubGateDto>> CancelRequestAsync(Guid me, Guid topicId, CancellationToken ct);
    Task<HubResult<HubTopicDto>> LetInAsync(Guid me, Guid topicId, Guid requestId, CancellationToken ct);
    Task<HubResult<HubTopicDto>> DeclineAsync(Guid me, Guid topicId, Guid requestId, CancellationToken ct);
}
