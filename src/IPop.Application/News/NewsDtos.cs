namespace IPop.Application.News;

// ── Create / Update payloads ─────────────────────────────────────────────

public record CreateNewsRequest(
    string Type,                  // "news" | "announcement" | "memo" | "condolence"
    string Title,
    string Body,
    DateTime? PublishAt = null,   // scheduled publish; null = immediately on approve
    bool RequiresAcknowledgement = false,
    bool IsPinned = false,
    IReadOnlyList<NewsTargetInput>? Targets = null,
    DateTime? AckDueAt = null,
    string? Mode = null,          // "draft" (default) | "publish" | "schedule" (uses PublishAt)
    IReadOnlyList<Guid>? AttachmentIds = null);

public record UpdateNewsRequest(
    string? Title = null,
    string? Body = null,
    string? Type = null,
    DateTime? PublishAt = null,
    bool? RequiresAcknowledgement = null,
    bool? IsPinned = null,
    IReadOnlyList<NewsTargetInput>? Targets = null,
    DateTime? AckDueAt = null,
    bool? ClearAckDueAt = null,
    bool? ClearPublishAt = null,
    IReadOnlyList<Guid>? AttachmentIds = null);   // full replace when non-null

/// kind: all|department|role|user|project; value: dept code / role name / user id (a NIK is still accepted) / project GUID.
/// Label and Hint are filled on the way out for "user" targets (name, then email or site) and ignored on the way in.
public record NewsTargetInput(string Kind, string? Value, string? Label = null, string? Hint = null);

// ── Read DTOs ────────────────────────────────────────────────────────────

public record NewsSummaryDto(
    Guid Id,
    string Type,
    string Title,
    string Status,
    string AuthorName,
    string AuthorNik,             // always "": the list never carries a NIK
    DateTime? PublishAt,
    DateTime? PublishedAt,
    bool IsPinned,
    DateTime? PinnedAt,
    bool RequiresAcknowledgement,
    IReadOnlyList<NewsTargetDto> Targets,
    bool IsAcknowledged,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string Summary = "",
    bool IsRead = false,
    bool IsSaved = false,
    int ViewCount = 0,
    int AttachmentCount = 0,
    DateTime? AckDueAt = null,
    DateTime? EditedAt = null,
    NewsVideoBriefDto? Video = null,
    string BodyFormat = "plain",
    int ContentVersion = 0,
    Guid? CoverMediaId = null,
    string CoverMode = "auto",
    string? CoverUrl = null);        // short-lived ticket address, minted by the API layer

public record NewsDetailDto(
    Guid Id,
    string Type,
    string Title,
    string Body,
    string Status,
    Guid AuthorId,
    string AuthorName,
    string AuthorNik,             // the author's own NIK or an Admin viewer only, else "" (avatar uses AuthorId)
    Guid? ApproverId,
    string? ApproverName,
    string? RejectionReason,
    DateTime? PublishAt,
    DateTime? PublishedAt,
    bool IsPinned,
    DateTime? PinnedAt,
    bool RequiresAcknowledgement,
    IReadOnlyList<NewsTargetDto> Targets,
    IReadOnlyList<NewsAuditDto> Audits,
    bool IsAcknowledged,
    int AckCount,
    int AckTotal,                 // 0 when not mandatory; else targeted user count
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? AckDueAt = null,
    DateTime? AcknowledgedAt = null,
    DateTime? EditedAt = null,
    bool IsSaved = false,
    int ViewCount = 0,
    IReadOnlyList<NewsAttachmentDto>? Attachments = null,
    bool CanManage = false,       // HR/Admin: ack report, audits, remind
    bool CanEdit = false,         // author of the post, or HR/Admin
    bool CanDelete = false,       // author of the post, or HR/Admin
    bool CanPublish = false,      // publish / unpublish / pin: HR/Admin only
    NewsVideoBriefDto? Video = null,
    string BodyFormat = "plain",
    int ContentVersion = 0,
    Guid? CoverMediaId = null,
    string CoverMode = "auto");

public record NewsAttachmentDto(Guid Id, string FileName, string ContentType, long Size);

/// One targeted reader in the acknowledgement report (HR/Admin only). Nik is filled for the Admin role only
/// (office rule: NIK and position are for admins); Position is never filled.
public record NewsAckEntryDto(Guid UserId, string? Nik, string Name, string? Department, string? Position, DateTime? AcknowledgedAt);
public record NewsAckReportDto(int Total, int Acknowledged, IReadOnlyList<NewsAckEntryDto> Entries);

/// Counts for the left navigation; HR/Admin also see drafts and scheduled.
/// ByType / UnreadByType: live posts per category ("news", "memo", "announcement", "condolence"), all and unread;
/// they drive the category tab counts on the News home.
public record NewsCountsDto(int All, int Unread, int NeedsAck, int Saved, int Pinned, int Scheduled, int Drafts, bool CanManage,
    IReadOnlyDictionary<string, int>? ByType = null, IReadOnlyDictionary<string, int>? UnreadByType = null);

/// A "user" target's Value is the user id (never a NIK); Label is the name, Hint the email or site.
public record NewsTargetDto(string Kind, string? Value, string? Label = null, string? Hint = null);
public record NewsAuditDto(Guid Id, Guid ActorId, string ActorName, string Action, string? Detail, DateTime CreatedAt);

public record PagedResult<T>(IReadOnlyList<T> Items, int TotalCount, int Page, int PageSize);

// ── Result wrappers ──────────────────────────────────────────────────────

public record NewsResultDto(bool Success, NewsDetailDto? News, string? Error);
