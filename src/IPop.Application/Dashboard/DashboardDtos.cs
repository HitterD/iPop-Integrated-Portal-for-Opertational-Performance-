namespace IPop.Application.Dashboard;

/// Everything the v6 Dashboard renders, in one round trip.
public record DashboardDto(
    string FirstName,
    DashboardKpis Kpis,
    IReadOnlyList<DashboardAgendaItem> Agenda,
    IReadOnlyList<DashboardAttentionItem> Attention,
    IReadOnlyList<DashboardTaskItem> MyTasks,
    IReadOnlyList<DashboardProjectItem> Projects,
    IReadOnlyList<DashboardChatItem> Chats,
    IReadOnlyList<DashboardNewsItem> News,
    IReadOnlyList<DashboardPersonItem> Online,
    int OnlineCount,
    IReadOnlyList<DashboardStatusItem> Status,
    IReadOnlyList<DashboardNoteItem> Notes,
    IReadOnlyList<DashboardTransferItem> Transfers,
    bool IsAdmin,
    // Same rule as NewsService.CanManageAsync (Admin, news.publish or news.approve): gates "New post".
    bool CanPostNews = false);

public record DashboardKpis(
    int MailUnread, int MailInbox,
    int ChatUnread, int ChatRooms,
    int OpenTasks, int OverdueTasks,
    DateTime? NextMeetingAt, string? NextMeetingTitle, Guid? NextMeetingId,
    int AckPending,
    int MissedCalls);

/// Kind follows the calendar feed; timed bounds are UTC, date-only entries set AllDay.
public record DashboardAgendaItem(string Kind, Guid Id, string Title, string Sub, DateTime? StartAt, DateTime? EndAt,
    bool Ended, bool Overdue, string Url, string? RoomName, bool AllDay = false, string? Source = null);

/// Kind: "ack" | "missed-call" | "mention" | "note" | "overdue" | "ticket" (iDesk marked it resolved, waits for my confirmation).
/// RefId: the post, call, message, delivery, task or ticket behind the row (its stable identity between two reads).
/// ActionUrl: where the button goes when that is not Url (the ticket in iDesk).
/// PeerUserId: the caller of a missed call (avatar, call back). PeerNik is the legacy key, admins only (null for everyone else).
public record DashboardAttentionItem(string Kind, string Title, string Sub, string Cta, string Url, string? PeerNik = null, Guid? PeerUserId = null,
    Guid? RefId = null, string? ActionUrl = null);

/// Status / StatusOptionId: where the task stands now, so completing it from the Dashboard can be undone.
public record DashboardTaskItem(Guid Id, Guid ProjectId, string Title, string ProjectName, DateTime? DueDate, bool Overdue,
    string Status = "todo", Guid? StatusOptionId = null);

public record DashboardProjectItem(Guid Id, string Name, string Status, int Done, int Total, int Progress);

/// PeerUserId: the other person in a DM (for their photo); null for groups.
/// PeerNik is the legacy key, admins only (null for everyone else); a client that still reads it simply shows initials.
public record DashboardChatItem(Guid Id, string Type, string Name, string? LastMessage, DateTime? LastMessageAt, int Unread, string? AvatarColor,
    string? PeerNik = null, Guid? PeerUserId = null);

public record DashboardNewsItem(Guid Id, string Type, string Title, DateTime? PublishedAt, bool NeedsAck);

/// UserId identifies the person (avatar, profile link, live presence). Nik is the legacy key for tabs that still read it:
/// the real NIK for an admin, "" for everyone else (office rule: NIK is never sent to non-admins).
public record DashboardPersonItem(Guid UserId, string Name, string Status, string Nik = "");

/// Pages I opened lately (or own), newest first. Sub is "Edited by …" / "You" plus when.
public record DashboardNoteItem(Guid Id, string Title, string? Emoji, string EditedBy, DateTime UpdatedAt, bool Favorite);

/// Background copy/move/delete jobs from Files. Status: "Queued" | "Running" | "Completed" | "CompletedWithErrors" | "Failed".
public record DashboardTransferItem(Guid Id, string Kind, string Status, int TotalFiles, int CompletedFiles, int FailedFiles,
    string Server, string? DestDir, DateTime? FinishedAt);

/// State: "ok" | "warn" | "unknown".
public record DashboardStatusItem(string Label, string State, string Note);

public interface IDashboardService
{
    Task<DashboardDto?> GetAsync(Guid userId, CancellationToken ct = default);

    /// Just the "Team online" card. Presence changes re-read this, not the whole dashboard:
    /// every open Dashboard reacts to every sign-in, so a full reload there stalled the API.
    Task<DashboardOnlineDto> OnlineAsync(Guid userId, CancellationToken ct = default);
}

public record DashboardOnlineDto(IReadOnlyList<DashboardPersonItem> Online, int OnlineCount);
