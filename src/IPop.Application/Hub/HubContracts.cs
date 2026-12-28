namespace IPop.Application.Hub;

/// The Hub — private cross-department topics (docs/superpowers/specs/2026-11-21-the-hub-design.md; BIGIS 68 redesign
/// in the Threads/X style). Shared by the API and the Web client.
public static class HubKinds
{
    public const string Problem = "problem";
    public const string Clarity = "clarity";
    public const string Idea = "idea";
    public const string Change = "change";
    public const string Buy = "buy";
    public const string Other = "other";
    public static readonly IReadOnlyList<string> All = [Problem, Clarity, Idea, Change, Buy, Other];

    public static string Label(string kind) => kind switch
    {
        Problem => "Problem",
        Clarity => "Need clarity",
        Idea => "Idea",
        Change => "Product change",
        Buy => "Before you buy",
        _ => "Other",
    };
}

public static class HubStatus
{
    public const string New = "new";
    public const string Ongoing = "ongoing";
    public const string Solved = "solved";
}

public static class HubEvents
{
    /// (topicId) — to the topic's members: something changed, re-read the list / the open topic.
    public const string Changed = "hubChanged";
    /// (HubEditingDto) — to the topic's members: someone is editing a resolution point right now.
    public const string Editing = "hubEditing";
    public const string BadgeKey = "hub";
    public const string Permission = "hub.use";
    public const int TitleMax = 200;
    public const int NeedMax = 4000;
    public const int BodyMax = 8000;
    public const int SummaryMax = 2000;
    public const int PointMax = 2000;
    public const int ReasonMax = 280;
    public const int RequestReasonMax = 500;
    /// One file in a topic, enforced by the browser and the server alike.
    public const long MaxFileBytes = 100L * 1024 * 1024;
    public const int MaxInvite = 200;
    /// Reactions besides "Noted".
    public static readonly IReadOnlyList<string> Emojis = ["👍", "✅", "👀", "❓"];
}

public sealed record HubPersonDto(Guid Id, string Name, string? Department, string? PhotoUrl);

public sealed record HubTopicListItemDto(
    Guid Id, string Kind, string Title, string Status, DateTime CreatedAt, DateTime LastActivityAt,
    DateTime? DueDate, DateTime? SolvedAt, HubPersonDto CreatedBy, IReadOnlyList<HubPersonDto> People,
    int DepartmentCount, int Replies, bool Unread, bool WaitingForMe, bool MeLate,
    IReadOnlyList<string> WaitingFor, IReadOnlyList<string> LateFor, string? LastAuthor, string? LastPreview,
    bool Overdue = false, int Requests = 0, IReadOnlyList<string>? Files = null);

public sealed record HubCountsDto(int Mine, int New, int Ongoing, int Solved);

public sealed record HubListDto(IReadOnlyList<HubTopicListItemDto> Topics, HubCountsDto Counts);

public sealed record HubAskDto(Guid Id, Guid PostId, HubPersonDto To, HubPersonDto AskedBy, string Question,
    DateTime CreatedAt, DateTime? AnsweredAt, bool Late, DateTime? LastRemindedAt);

public sealed record HubFileDto(Guid Id, string FileName, string ContentType, long Size, string Url, Guid? PostId, string Uploader);

/// One emoji on a post: how many, who (short names), and whether I am one of them.
public sealed record HubReactionDto(string Emoji, int Count, IReadOnlyList<string> Names, bool Mine);

public sealed record HubPostDto(Guid Id, Guid? ParentId, HubPersonDto? Author, string Body, string Kind, DateTime CreatedAt,
    bool IsNew, IReadOnlyList<HubFileDto> Files, Guid? AskTo, string? AskToName, bool AskAnswered,
    DateTime? EditedAt = null, bool Deleted = false, IReadOnlyList<string>? NotedBy = null, bool NotedByMe = false, bool Pinned = false,
    Guid? ReplyToId = null, string? ReplyToName = null, string? ReplyQuote = null, IReadOnlyList<HubReactionDto>? Reactions = null,
    string? Event = null, string? EventNote = null, bool Holding = false, Guid? QuotedPostId = null);

/// Who in the topic has read it up to the latest post ("Seen by 3 of 4"), and who hasn't yet.
public sealed record HubSeenDto(int Seen, int Total, IReadOnlyList<string> NotYet, IReadOnlyList<Guid>? SeenIds = null);

public sealed record HubTopicDto(
    Guid Id, string Kind, string Title, string Need, string Status, DateTime CreatedAt, DateTime? DueDate,
    HubPersonDto CreatedBy, IReadOnlyList<HubPersonDto> People, IReadOnlyList<string> Departments,
    IReadOnlyList<HubPostDto> Posts, IReadOnlyList<HubAskDto> Asks, IReadOnlyList<HubFileDto> Files,
    DateTime? SolvedAt, HubPersonDto? SolvedBy, DateTime? ReadUpTo, Guid? PinnedPostId, HubSeenDto Seen,
    HubResolutionDto Resolution, IReadOnlyList<HubAccessRequestDto> Requests, bool CanSolve,
    IReadOnlyDictionary<string, string>? MentionNames = null)
{
    /// Display name for a mention token key ("u:{id}" / "d:{id}"), from the directory, never from the token's own text.
    public string? NameFor(HubSegment s) => MentionNames is null ? null
        : MentionNames.TryGetValue(HubMentions.Key(s), out var n) ? n : null;
}

public sealed record CreateHubTopicRequest(string? Kind, string? Title, string? Need, DateTime? DueDate, IReadOnlyList<Guid>? People,
    IReadOnlyList<Guid>? AttachmentIds = null, Guid? AskUserId = null);
public sealed record CreateHubPostRequest(string? Body, Guid? ParentId, Guid? AskUserId, IReadOnlyList<Guid>? AttachmentIds, bool Holding = false,
    Guid? QuotedPostId = null);
public sealed record EditHubPostRequest(string? Body);
public sealed record HubPinRequest(Guid? PostId);
public sealed record HubReactRequest(string? Emoji);
public sealed record HubUploadDto(Guid Id, string FileName, string ContentType, long Size, string Url);

/// What a Hub call came back with: Success, or an error code ("not_found", "invalid", "rule", "rate_limited",
/// "forbidden", "solved", "conflict").
public sealed record HubResult<T>(bool Success, T? Value, string? Error, string? Message = null)
{
    public static HubResult<T> Ok(T value) => new(true, value, null);
    public static HubResult<T> Fail(string code, string message) => new(false, default, code, message);
}

public interface IHubService
{
    Task<HubListDto> ListAsync(Guid me, string? filter, string? q, CancellationToken ct);
    /// markRead: only when the person is looking at it (tab visible and focused); background refreshes peek.
    Task<HubResult<HubTopicDto>> GetAsync(Guid me, Guid topicId, bool markRead, CancellationToken ct);
    Task<HubResult<bool>> MarkReadAsync(Guid me, Guid topicId, CancellationToken ct);
    Task<HubResult<HubTopicDto>> CreateAsync(Guid me, CreateHubTopicRequest req, CancellationToken ct);
    Task<HubResult<HubTopicDto>> PostAsync(Guid me, Guid topicId, CreateHubPostRequest req, CancellationToken ct);
    Task<HubResult<HubTopicDto>> EditPostAsync(Guid me, Guid topicId, Guid postId, EditHubPostRequest req, CancellationToken ct);
    Task<HubResult<HubTopicDto>> DeletePostAsync(Guid me, Guid topicId, Guid postId, CancellationToken ct);
    /// Toggles my "Noted" on a post (not my own).
    Task<HubResult<HubTopicDto>> NoteAsync(Guid me, Guid topicId, Guid postId, CancellationToken ct);
    /// Toggles one of my emoji reactions on a post.
    Task<HubResult<HubTopicDto>> ReactAsync(Guid me, Guid topicId, Guid postId, string? emoji, CancellationToken ct);
    /// Pins a reply as the answer, or unpins it when postId is null or already pinned.
    Task<HubResult<HubTopicDto>> PinAsync(Guid me, Guid topicId, Guid? postId, CancellationToken ct);
    Task<HubResult<bool>> RemindAsync(Guid me, Guid topicId, Guid askId, CancellationToken ct);
    Task<bool> IsMemberAsync(Guid me, Guid topicId, CancellationToken ct);
    /// Ties an upload to a topic (topicId) or keeps it as my own pending upload for a new topic (topicId null).
    Task<HubResult<bool>> LinkUploadAsync(Guid me, Guid topicId, Guid attachmentId, CancellationToken ct);
    Task<int> WaitingCountAsync(Guid me, CancellationToken ct);
}
