using IPop.Core.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

// Alias: the sibling folder IPop.Infrastructure.Mail creates a namespace that shadows the Mail entity type
// inside the IPop.Infrastructure tree. Pin the entity via an alias that wins for this file.
using Mail = IPop.Core.Entities.Mail;

namespace IPop.Infrastructure.Persistence;

public class IPopDbContext(DbContextOptions<IPopDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Division> Divisions => Set<Division>();
    public DbSet<OrgNode> OrgNodes => Set<OrgNode>();
    public DbSet<UserOrgNode> UserOrgNodes => Set<UserOrgNode>();
    public DbSet<OrgPosition> OrgPositions => Set<OrgPosition>();
    public DbSet<ApproverChain> ApproverChains => Set<ApproverChain>();
    public DbSet<OrgPositionHolder> OrgPositionHolders => Set<OrgPositionHolder>();
    public DbSet<OrgChartPublication> OrgChartPublications => Set<OrgChartPublication>();
    public DbSet<DirGroup> DirGroups => Set<DirGroup>();
    public DbSet<UserDirGroup> UserDirGroups => Set<UserDirGroup>();
    public DbSet<User> Users => Set<User>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<HrisSyncState> HrisSyncState => Set<HrisSyncState>();
    public DbSet<HrisSyncRun> HrisSyncRuns => Set<HrisSyncRun>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<SynologyCredential> SynologyCredentials => Set<SynologyCredential>();
    public DbSet<FileOperation> FileOperations => Set<FileOperation>();
    public DbSet<KeptEdit> KeptEdits => Set<KeptEdit>();
    public DbSet<UserPermissionOverride> UserPermissionOverrides => Set<UserPermissionOverride>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<UserFavoriteContact> UserFavoriteContacts => Set<UserFavoriteContact>();
    public DbSet<UserTutorialState> UserTutorialStates => Set<UserTutorialState>();
    public DbSet<UserUiPref> UserUiPrefs => Set<UserUiPref>();
    public DbSet<NotifierDevice> NotifierDevices => Set<NotifierDevice>();
    public DbSet<RemoteSession> RemoteSessions => Set<RemoteSession>();
    public DbSet<RemoteMachine> RemoteMachines => Set<RemoteMachine>();
    public DbSet<RemoteMedia> RemoteMedia => Set<RemoteMedia>();
    public DbSet<RemoteHelperBlock> RemoteHelperBlocks => Set<RemoteHelperBlock>();

    // Chat entities
    public DbSet<ChatRoom> ChatRooms => Set<ChatRoom>();
    public DbSet<ChatRoomMember> ChatRoomMembers => Set<ChatRoomMember>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<ChatMessageEdit> ChatMessageEdits => Set<ChatMessageEdit>();
    public DbSet<UserPhoto> UserPhotos => Set<UserPhoto>();
    public DbSet<ChatAttachment> ChatAttachments => Set<ChatAttachment>();
    public DbSet<ChatReaction> ChatReactions => Set<ChatReaction>();
    public DbSet<ChatReadReceipt> ChatReadReceipts => Set<ChatReadReceipt>();
    public DbSet<ChatPinnedMessage> ChatPinnedMessages => Set<ChatPinnedMessage>();
    public DbSet<ChatSavedMessage> ChatSavedMessages => Set<ChatSavedMessage>();
    public DbSet<ChatRoomUserSettings> ChatRoomUserSettings => Set<ChatRoomUserSettings>();
    public DbSet<UserBlock> UserBlocks => Set<UserBlock>();
    public DbSet<ChatMention> ChatMentions => Set<ChatMention>();
    public DbSet<ChatMembershipAudit> ChatMembershipAudits => Set<ChatMembershipAudit>();
    public DbSet<ChatSticker> ChatStickers => Set<ChatSticker>();
    public DbSet<ChatGroupAvatar> ChatGroupAvatars => Set<ChatGroupAvatar>();
    public DbSet<UserSticker> UserStickers => Set<UserSticker>();
    public DbSet<StickerUsage> StickerUsages => Set<StickerUsage>();

    // Notification Gateway entities
    public DbSet<NotificationGatewayClient> NotificationGatewayClients => Set<NotificationGatewayClient>();
    public DbSet<NotificationRequest> NotificationRequests => Set<NotificationRequest>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<NotificationSenderRule> NotificationSenderRules => Set<NotificationSenderRule>();
    public DbSet<ImportantOnlyOverride> ImportantOnlyOverrides => Set<ImportantOnlyOverride>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<PushJob> PushJobs => Set<PushJob>();
    public DbSet<PushDelivery> PushDeliveries => Set<PushDelivery>();
    public DbSet<AppReleasePilot> AppReleasePilots => Set<AppReleasePilot>();
    // Kalender & Rapat
    public DbSet<Meeting> Meetings => Set<Meeting>();
    public DbSet<MeetingAttendee> MeetingAttendees => Set<MeetingAttendee>();
    public DbSet<CalendarEvent> CalendarEvents => Set<CalendarEvent>();
    public DbSet<MeetingReminder> MeetingReminders => Set<MeetingReminder>();
    public DbSet<CalendarSettings> CalendarSettings => Set<CalendarSettings>();
    public DbSet<CalendarSubscription> CalendarSubscriptions => Set<CalendarSubscription>();
    public DbSet<CalendarDelegate> CalendarDelegates => Set<CalendarDelegate>();
    public DbSet<CalendarGroupShare> CalendarGroupShares => Set<CalendarGroupShare>();
    public DbSet<CompanyHoliday> CompanyHolidays => Set<CompanyHoliday>();
    public DbSet<ExternalCalendarAccount> ExternalCalendarAccounts => Set<ExternalCalendarAccount>();
    public DbSet<CalendarIcsFeed> CalendarIcsFeeds => Set<CalendarIcsFeed>();
    public DbSet<CalendarEventType> CalendarEventTypes => Set<CalendarEventType>();

    // Mail entities (use fully-qualified name to avoid shadowing by sibling namespace IPop.Infrastructure.Mail)
    public DbSet<IPop.Core.Entities.Mail> Mails => Set<IPop.Core.Entities.Mail>();
    public DbSet<MailRecipient> MailRecipients => Set<MailRecipient>();
    public DbSet<MailGroup> MailGroups => Set<MailGroup>();
    public DbSet<MailGroupMember> MailGroupMembers => Set<MailGroupMember>();
    public DbSet<MailNotifyJob> MailNotifyJobs => Set<MailNotifyJob>();
    public DbSet<MailAttachment> MailAttachments => Set<MailAttachment>();
    public DbSet<MailInlineImage> MailInlineImages => Set<MailInlineImage>();
    // Surat Lanjutan (Fase 3)
    public DbSet<MailLabel> MailLabels => Set<MailLabel>();
    public DbSet<MailTag> MailTags => Set<MailTag>();
    public DbSet<MailOfficialTag> MailOfficialTags => Set<MailOfficialTag>();
    public DbSet<MailLabelAssignment> MailLabelAssignments => Set<MailLabelAssignment>();
    public DbSet<MailRule> MailRules => Set<MailRule>();
    public DbSet<MailTemplate> MailTemplates => Set<MailTemplate>();
    public DbSet<MailAutoReplySetting> MailAutoReplySettings => Set<MailAutoReplySetting>();

    // Projects entities
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectTask> ProjectTasks => Set<ProjectTask>();
    public DbSet<ProjectGroup> ProjectGroups => Set<ProjectGroup>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<ProjectTaskAssignee> ProjectTaskAssignees => Set<ProjectTaskAssignee>();
    public DbSet<ProjectField> ProjectFields => Set<ProjectField>();
    public DbSet<ProjectTaskFieldValue> ProjectTaskFieldValues => Set<ProjectTaskFieldValue>();
    public DbSet<ProjectTaskDependency> ProjectTaskDependencies => Set<ProjectTaskDependency>();
    public DbSet<ProjectStatusOption> ProjectStatusOptions => Set<ProjectStatusOption>();
    public DbSet<ProjectStatusSet> ProjectStatusSets => Set<ProjectStatusSet>();
    public DbSet<ProjectTaskChecklistItem> ProjectTaskChecklistItems => Set<ProjectTaskChecklistItem>();
    public DbSet<ProjectSavedView> ProjectSavedViews => Set<ProjectSavedView>();
    public DbSet<TaskTimeEntry> TaskTimeEntries => Set<TaskTimeEntry>();
    public DbSet<ProjectRoom> ProjectRooms => Set<ProjectRoom>();
    public DbSet<WorkCalendarEntry> WorkCalendarEntries => Set<WorkCalendarEntry>();
    // Diskusi Tugas (Fase 2)
    public DbSet<ProjectTaskComment> ProjectTaskComments => Set<ProjectTaskComment>();
    public DbSet<ProjectTaskActivity> ProjectTaskActivities => Set<ProjectTaskActivity>();
    public DbSet<ProjectTaskAttachment> ProjectTaskAttachments => Set<ProjectTaskAttachment>();
    public DbSet<ProjectTaskFile> ProjectTaskFiles => Set<ProjectTaskFile>();
    public DbSet<ProjectTaskReminder> ProjectTaskReminders => Set<ProjectTaskReminder>();
    // Rencana & Laporan (Fase 4)
    public DbSet<ProjectTemplate> ProjectTemplates => Set<ProjectTemplate>();
    public DbSet<ProjectTemplateTask> ProjectTemplateTasks => Set<ProjectTemplateTask>();
    public DbSet<ProjectTemplateGroup> ProjectTemplateGroups => Set<ProjectTemplateGroup>();
    public DbSet<ProjectTemplateMilestone> ProjectTemplateMilestones => Set<ProjectTemplateMilestone>();
    public DbSet<ProjectMilestone> ProjectMilestones => Set<ProjectMilestone>();
    public DbSet<ProjectMilestoneTask> ProjectMilestoneTasks => Set<ProjectMilestoneTask>();
    public DbSet<ProjectForm> ProjectForms => Set<ProjectForm>();
    public DbSet<ProjectFormSubmission> ProjectFormSubmissions => Set<ProjectFormSubmission>();
    public DbSet<ProjectAutomation> ProjectAutomations => Set<ProjectAutomation>();
    public DbSet<ProjectBaseline> ProjectBaselines => Set<ProjectBaseline>();
    public DbSet<ProjectBaselineTask> ProjectBaselineTasks => Set<ProjectBaselineTask>();
    // Notes
    public DbSet<NotePage> NotePages => Set<NotePage>();
    public DbSet<NoteUpdate> NoteUpdates => Set<NoteUpdate>();
    public DbSet<NoteShare> NoteShares => Set<NoteShare>();
    public DbSet<NoteFavorite> NoteFavorites => Set<NoteFavorite>();
    public DbSet<NoteVisit> NoteVisits => Set<NoteVisit>();
    public DbSet<NoteVersion> NoteVersions => Set<NoteVersion>();
    public DbSet<NoteThread> NoteThreads => Set<NoteThread>();
    public DbSet<NoteComment> NoteComments => Set<NoteComment>();
    public DbSet<NoteCommentReaction> NoteCommentReactions => Set<NoteCommentReaction>();
    public DbSet<NoteTodoDue> NoteTodoDues => Set<NoteTodoDue>();
    public DbSet<NoteRecurrence> NoteRecurrences => Set<NoteRecurrence>();
    public DbSet<NoteLink> NoteLinks => Set<NoteLink>();
    public DbSet<NoteTemplate> NoteTemplates => Set<NoteTemplate>();
    public DbSet<NoteView> NoteViews => Set<NoteView>();
    public DbSet<NoteLibraryItem> NoteLibraryItems => Set<NoteLibraryItem>();
    public DbSet<NoteBoardTemplate> NoteBoardTemplates => Set<NoteBoardTemplate>();
    public DbSet<NoteAttachment> NoteAttachments => Set<NoteAttachment>();
    public DbSet<NoteFilePreview> NoteFilePreviews => Set<NoteFilePreview>();

    // News & Memos entities (single table with type enum: news/announcement/memo)
    public DbSet<NewsPost> NewsPosts => Set<NewsPost>();
    public DbSet<NewsTarget> NewsTargets => Set<NewsTarget>();
    public DbSet<NewsAcknowledgement> NewsAcknowledgements => Set<NewsAcknowledgement>();
    public DbSet<NewsAudit> NewsAudits => Set<NewsAudit>();
    public DbSet<NewsComment> NewsComments => Set<NewsComment>();
    public DbSet<NewsLike> NewsLikes => Set<NewsLike>();
    public DbSet<NewsRead> NewsReads => Set<NewsRead>();
    public DbSet<NewsBookmark> NewsBookmarks => Set<NewsBookmark>();
    public DbSet<NewsAttachment> NewsAttachments => Set<NewsAttachment>();
    public DbSet<NewsVideo> NewsVideos => Set<NewsVideo>();
    public DbSet<NewsVideoView> NewsVideoViews => Set<NewsVideoView>();
    // Composer (private drafts + media references)
    public DbSet<NewsComposerDraft> NewsComposerDrafts => Set<NewsComposerDraft>();
    public DbSet<NewsComposerMedia> NewsComposerMedia => Set<NewsComposerMedia>();
    public DbSet<NewsComposerDraftMedia> NewsComposerDraftMedia => Set<NewsComposerDraftMedia>();
    public DbSet<NewsComposerDraftAttachment> NewsComposerDraftAttachments => Set<NewsComposerDraftAttachment>();
    public DbSet<NewsPostMedia> NewsPostMedia => Set<NewsPostMedia>();

    // Calls stub entities (signaling only — no media transport this wave)
    public DbSet<CallRoom> CallRooms => Set<CallRoom>();
    public DbSet<CallParticipant> CallParticipants => Set<CallParticipant>();
    public DbSet<CallHistory> CallHistories => Set<CallHistory>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<HallRoom> HallRooms => Set<HallRoom>();
    public DbSet<MeetingRecording> MeetingRecordings => Set<MeetingRecording>();
    public DbSet<MeetingRecordingViewer> MeetingRecordingViewers => Set<MeetingRecordingViewer>();
    public DbSet<MeetingRoomGuest> MeetingRoomGuests => Set<MeetingRoomGuest>();
    public DbSet<MeetingRemovedAttendee> MeetingRemovedAttendees => Set<MeetingRemovedAttendee>();
    public DbSet<MeetingRingRow> MeetingRings => Set<MeetingRingRow>();
    public DbSet<MeetingWithdrawnAttendee> MeetingWithdrawnAttendees => Set<MeetingWithdrawnAttendee>();
    public DbSet<MeetingRoomOwnership> MeetingRoomOwnerships => Set<MeetingRoomOwnership>();
    public DbSet<MeetingChatMessage> MeetingChatMessages => Set<MeetingChatMessage>();
    public DbSet<MeetingChatImage> MeetingChatImages => Set<MeetingChatImage>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<EmailOutboxMessage> EmailOutbox => Set<EmailOutboxMessage>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<SearchHistory> SearchHistories => Set<SearchHistory>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketEvent> TicketEvents => Set<TicketEvent>();
    public DbSet<TicketUserState> TicketUserStates => Set<TicketUserState>();
    public DbSet<TicketRefCounter> TicketRefCounters => Set<TicketRefCounter>();
    public DbSet<IdeskWebhookReceipt> IdeskWebhookReceipts => Set<IdeskWebhookReceipt>();
    public DbSet<HubTopic> HubTopics => Set<HubTopic>();
    public DbSet<HubMember> HubMembers => Set<HubMember>();
    public DbSet<HubPost> HubPosts => Set<HubPost>();
    public DbSet<HubAsk> HubAsks => Set<HubAsk>();
    public DbSet<HubAttachment> HubAttachments => Set<HubAttachment>();
    public DbSet<HubNote> HubNotes => Set<HubNote>();
    public DbSet<HubReaction> HubReactions => Set<HubReaction>();
    public DbSet<HubAccessRequest> HubAccessRequests => Set<HubAccessRequest>();
    public DbSet<HubResolutionPoint> HubResolutionPoints => Set<HubResolutionPoint>();
    public DbSet<HubResolutionChange> HubResolutionChanges => Set<HubResolutionChange>();
    public DbSet<HubAgreement> HubAgreements => Set<HubAgreement>();

    /// Rooms 6–10 are not seeded here on purpose: an older API lists every HallRooms row, so a migration would open them during a
    /// rollout or after a rollback. HallRoomRows adds them when MeetingRooms:TenRooms is on; the query filter hides them when off.
    private int OpenHallRooms => IPop.Application.Hall.HallBooking.Rooms.Length;

    private static readonly HallRoom[] HallRooms_Seed =
    [
        new() { Id = Guid.Parse("5a11a000-0000-4000-8000-000000000001"), Key = "robusta", Name = "Robusta", Capacity = 20, SortOrder = 1 },
        new() { Id = Guid.Parse("5a11a000-0000-4000-8000-000000000002"), Key = "arabika", Name = "Arabika", Capacity = 20, SortOrder = 2 },
        new() { Id = Guid.Parse("5a11a000-0000-4000-8000-000000000003"), Key = "kalosi", Name = "Kalosi", Capacity = 20, SortOrder = 3 },
        new() { Id = Guid.Parse("5a11a000-0000-4000-8000-000000000004"), Key = "kapal-api", Name = "Kapal Api", Capacity = 20, SortOrder = 4 },
        new() { Id = Guid.Parse("5a11a000-0000-4000-8000-000000000005"), Key = "toraja", Name = "Toraja", Capacity = 20, SortOrder = 5 },
    ];

    protected override void OnModelCreating(ModelBuilder b)
    {
        // "Sign in with iPop" (OpenIddict): applications, authorizations, scopes, tokens.
        b.UseOpenIddict(); RemoteModelConfiguration.Apply(b); // remote help v3 parts live in RemoteModelConfiguration.cs
        b.ApplyConfiguration(new AppReleasePilotConfiguration());
        ExternalCalendarModelConfiguration.Apply(b); // connected calendars + ICS feed (#110)
        CalendarEventTypeModelConfiguration.Apply(b); // Admin → Event types (#206)
        GroupEventModelConfiguration.Apply(b);
        b.Entity<HallRoom>(e =>
        {
            e.HasIndex(x => x.Key).IsUnique();
            e.Property(x => x.Key).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Facilities).HasMaxLength(200);
            e.HasData(HallRooms_Seed);
            e.HasQueryFilter(x => x.SortOrder <= OpenHallRooms);
        });
        b.Entity<MeetingRoomOwnership>(e =>
        {
            e.Property(x => x.RoomKey).HasMaxLength(32);
            e.HasIndex(x => new { x.RoomKey, x.MeetingId }).IsUnique();
            // Deliberately no FK: mutable/deleted meetings must never erase takeover history.
        });
        b.Entity<MeetingRecording>(e =>
        {
            e.Property(x => x.RoomKey).HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.EgressId).HasMaxLength(64);
            e.Property(x => x.SpoolPath).HasMaxLength(500);
            e.Property(x => x.NasPath).HasMaxLength(500);
            e.HasIndex(x => new { x.RoomKey, x.Status });
            e.HasIndex(x => x.RoomKey).IsUnique().HasFilter("\"Status\" = 0").HasDatabaseName("IX_MeetingRecordings_OneLivePerRoom");
            e.HasMany(x => x.Viewers).WithOne().HasForeignKey(v => v.RecordingId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MeetingRecordingViewer>(e =>
        {
            e.HasKey(x => new { x.RecordingId, x.UserId });
            e.HasIndex(x => x.UserId);
        });
        b.Entity<MeetingChatMessage>(e =>
        {
            // No FK to Meeting or MeetingRecording: lines outlive both, MeetingChatCleanup removes them.
            e.Property(x => x.RoomKey).HasMaxLength(32);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Text).HasMaxLength(2000);
            e.HasIndex(x => new { x.MeetingId, x.SentAt });
            e.HasIndex(x => x.RecordingId);
        });
        b.Entity<MeetingChatImage>(e =>
        {
            e.Property(x => x.FileName).HasMaxLength(200);
            e.Property(x => x.MimeType).HasMaxLength(32);
            e.Property(x => x.StorageServer).HasMaxLength(200);
            e.HasIndex(x => new { x.MessageId, x.Position });
            e.HasIndex(x => x.MeetingId);
        });
        b.Entity<MeetingRoomGuest>(e =>
        {
            e.HasKey(x => new { x.MeetingId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne<Meeting>().WithMany().HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MeetingRingRow>(e =>
        {
            e.Property(x => x.EndReason).HasMaxLength(20);
            e.HasIndex(x => new { x.UserId, x.ExpiresAt });
            e.HasIndex(x => new { x.MeetingId, x.UserId });
            e.HasOne<Meeting>().WithMany().HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MeetingRemovedAttendee>(e =>
        {
            e.HasKey(x => new { x.MeetingId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne<Meeting>().WithMany().HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Department>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Head).WithMany().HasForeignKey(x => x.HeadUserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<Site>(e => e.HasIndex(x => x.Code).IsUnique());
        b.Entity<Division>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Head).WithMany().HasForeignKey(x => x.HeadUserId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.Nik).IsUnique();
            // "Who is online": Dashboard's online list and the presence sweep filter on recent heartbeats.
            e.HasIndex(x => x.PresenceLastSeenAt);
            e.Property(x => x.Email).HasMaxLength(320);
            e.HasOne(x => x.Department).WithMany(d => d.Members).HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Division).WithMany().HasForeignKey(x => x.DivisionId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<UserPhoto>(e =>
        {
            e.HasIndex(x => x.UserId);
            e.Property(x => x.ContentType).HasMaxLength(32);
            e.Property(x => x.LargeContentType).HasMaxLength(32);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AuthSession>(e =>
        {
            e.HasIndex(x => x.RefreshTokenHash).IsUnique();
            // Asked on every request (AccessTokenGuard). About 99% of the rows are revoked by refresh rotation; only live ones are indexed.
            e.HasIndex(x => new { x.FamilyId, x.ExpiresAt }).HasFilter("\"RevokedAt\" IS NULL");
            e.HasOne(x => x.User).WithMany(u => u.Sessions).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HrisSyncState>().HasData(new HrisSyncState { Id = 1 });
        b.Entity<HrisSyncRun>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.StartedAt);
            e.Property(x => x.TriggeredBy).HasMaxLength(32);
        });
        b.Entity<AuditLog>(e =>
        {
            e.HasIndex(x => x.CreatedAt);
            // Per-record history (approval chain history, org-chart undo): filtered on Action + EntityId.
            e.HasIndex(x => new { x.Action, x.EntityId });
        });
        b.Entity<UserFavoriteContact>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ContactNik }).IsUnique();
            e.Property(x => x.ContactNik).HasMaxLength(32);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<UserTutorialState>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ModuleKey }).IsUnique();
            e.Property(x => x.ModuleKey).HasMaxLength(32);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NotifierDevice>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.DeviceKey }).IsUnique();
            e.HasIndex(x => x.LastSeenAt);
            e.Property(x => x.DeviceKey).HasMaxLength(64);
            e.Property(x => x.MachineName).HasMaxLength(64);
            e.Property(x => x.WindowsUser).HasMaxLength(128);
            e.Property(x => x.OsVersion).HasMaxLength(128);
            e.Property(x => x.AppVersion).HasMaxLength(32);
            e.Property(x => x.LocalIps).HasMaxLength(256);
            e.Property(x => x.RemoteIp).HasMaxLength(64);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Machine).WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<RemoteMachine>(e =>
        {
            e.HasIndex(x => x.MachineKey).IsUnique();
            e.HasIndex(x => x.ConnectId).IsUnique();
            e.Property(x => x.MachineKey).HasMaxLength(110);
            e.Property(x => x.ComputerName).HasMaxLength(64);
            e.Property(x => x.ConnectId).HasMaxLength(9);
            e.Property(x => x.PasswordHash).HasMaxLength(200);
        });
        b.Entity<RemoteSession>(e =>
        {
            e.HasIndex(x => x.RequestedAt);
            e.HasIndex(x => new { x.DeviceId, x.RequestedAt });
            e.HasIndex(x => new { x.HelperId, x.RequestedAt });
            e.Property(x => x.Room).HasMaxLength(64);
            e.Property(x => x.Mode).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.EndedBy).HasMaxLength(16);
            e.Property(x => x.Files).HasMaxLength(4000);
            e.Property(x => x.Permissions).HasMaxLength(64);
            e.HasOne(x => x.Helper).WithMany().HasForeignKey(x => x.HelperId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.TargetUser).WithMany().HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RemoteHelperBlock>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RemoteMedia>(e =>
        {
            e.HasIndex(x => x.OwnerId);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.ContentType).HasMaxLength(100);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<UserUiPref>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Key }).IsUnique();
            e.Property(x => x.Key).HasMaxLength(32);
            e.Property(x => x.Json).HasMaxLength(2048);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Role>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentRoleId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<UserRole>(e =>
        {
            e.HasKey(x => new { x.UserId, x.RoleId });
            e.HasOne(x => x.User).WithMany(u => u.UserRoles).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Role).WithMany(r => r.UserRoles).HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Permission>(e => e.HasIndex(x => x.Code).IsUnique());
        b.Entity<RolePermission>(e =>
        {
            e.HasKey(x => new { x.RoleId, x.PermissionId, x.DepartmentCode });
            e.HasOne(x => x.Role).WithMany(r => r.RolePermissions).HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Permission).WithMany(p => p.RolePermissions).HasForeignKey(x => x.PermissionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<UserPermissionOverride>(e =>
        {
            e.HasKey(x => new { x.UserId, x.PermissionId, x.DepartmentCode });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Permission).WithMany(p => p.UserOverrides).HasForeignKey(x => x.PermissionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<FileOperation>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(8);
            e.Property(x => x.SourceServer).HasMaxLength(16);
            e.Property(x => x.DestServer).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.DestDir).HasMaxLength(1024);
            e.Property(x => x.Error).HasMaxLength(1000);
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => x.Status);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<KeptEdit>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.DocKey).HasMaxLength(128);
            e.Property(x => x.Server).HasMaxLength(16);
            e.Property(x => x.Reason).HasMaxLength(24);
            e.Property(x => x.State).HasMaxLength(16);
            // One per document while its copy is there; a copy after a good save is a new one, with its own notification.
            e.HasIndex(x => x.DocKey).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
            e.HasMany(x => x.Authors).WithOne().HasForeignKey(x => x.KeptEditId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<KeptEditAuthor>(e =>
        {
            e.HasKey(x => new { x.KeptEditId, x.UserId });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SynologyCredential>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Server });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<OrgNode>(e =>
        {
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<UserOrgNode>(e =>
        {
            e.HasKey(x => new { x.UserId, x.OrgNodeId });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.OrgNode).WithMany(n => n.Members).HasForeignKey(x => x.OrgNodeId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ApproverChain>(e =>
        {
            e.HasKey(x => x.Nik);
            e.Property(x => x.Nik).HasMaxLength(32);
            e.Property(x => x.Slot1Nik).HasMaxLength(32); e.HasIndex(x => x.Slot1Nik);
            e.Property(x => x.Slot2Nik).HasMaxLength(32); e.HasIndex(x => x.Slot2Nik);
            e.Property(x => x.Slot3Nik).HasMaxLength(32); e.HasIndex(x => x.Slot3Nik);
            e.Property(x => x.Slot4Nik).HasMaxLength(32); e.HasIndex(x => x.Slot4Nik);
            e.Property(x => x.Slot5Nik).HasMaxLength(32); e.HasIndex(x => x.Slot5Nik);
            e.Property(x => x.Slot6Nik).HasMaxLength(32); e.HasIndex(x => x.Slot6Nik);
            e.Property(x => x.Slot7Nik).HasMaxLength(32); e.HasIndex(x => x.Slot7Nik);
            e.Property(x => x.Slot8Nik).HasMaxLength(32); e.HasIndex(x => x.Slot8Nik);
            e.Property(x => x.Slot9Nik).HasMaxLength(32); e.HasIndex(x => x.Slot9Nik);
            e.Property(x => x.SourceName).HasMaxLength(200);
            e.Property(x => x.SourceJobTitle).HasMaxLength(200);
            e.Property(x => x.SourceLevel).HasMaxLength(100);
            e.Property(x => x.SourceWorkLocation).HasMaxLength(100);
            e.Property(x => x.UpdatedByNik).HasMaxLength(32);
        });
        b.Entity<OrgPosition>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(200);
            // NoAction (checked at statement end) so Publish can replace the whole chart in one delete.
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.ParentId);
        });
        b.Entity<OrgPositionHolder>(e =>
        {
            e.HasKey(x => new { x.PositionId, x.UserId });
            e.HasOne(x => x.Position).WithMany(p => p.Holders).HasForeignKey(x => x.PositionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.UserId);
        });
        b.Entity<OrgChartPublication>(e => e.Property(x => x.PublishedByNik).HasMaxLength(50));
        b.Entity<DirGroup>(e =>
        {
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<UserDirGroup>(e =>
        {
            e.HasKey(x => new { x.UserId, x.DirGroupId });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.DirGroup).WithMany(g => g.Members).HasForeignKey(x => x.DirGroupId).OnDelete(DeleteBehavior.Cascade);
        });

        // Chat entities
        b.Entity<ChatRoom>(e =>
        {
            e.HasIndex(x => x.LastMessageAt);
            e.HasIndex(x => x.Type);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.AvatarColor).HasMaxLength(9); // #RRGGBB / #RRGGBBAA
            e.Property(x => x.AvatarUrl).HasMaxLength(500);
            e.Property(x => x.AllowMemberMentionAll).HasDefaultValue(true);
        });

        b.Entity<ChatRoomMember>(e =>
        {
            e.HasIndex(x => new { x.RoomId, x.UserId }).IsUnique().HasFilter("\"LeftAt\" IS NULL");
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.Room).WithMany(r => r.Members).HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatMessage>(e =>
        {
            e.HasIndex(x => new { x.RoomId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => new { x.RoomId, x.CreatedAt });
            e.HasIndex(x => new { x.ThreadParentId, x.CreatedAt });
            e.Property(x => x.Content).HasMaxLength(4000);
            e.HasOne(x => x.Room).WithMany(r => r.Messages).HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Sender).WithMany().HasForeignKey(x => x.SenderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.ReplyTo).WithMany().HasForeignKey(x => x.ReplyToId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.ThreadParent).WithMany().HasForeignKey(x => x.ThreadParentId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ChatMessageEdit>(e =>
        {
            e.HasIndex(x => x.MessageId);
            e.HasOne(x => x.Message).WithMany(m => m.EditHistory).HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatAttachment>(e =>
        {
            e.HasIndex(x => x.MessageId);
            e.HasIndex(x => new { x.CreatedAt, x.MessageId });
            e.HasOne(x => x.Message).WithMany(m => m.Attachments).HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatReaction>(e =>
        {
            e.HasKey(x => new { x.MessageId, x.UserId, x.Emoji });
            e.HasOne(x => x.Message).WithMany(m => m.Reactions).HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatReadReceipt>(e =>
        {
            e.HasKey(x => new { x.MessageId, x.UserId });
            e.Property(x => x.DeliveredAt).IsRequired(false);
            e.Property(x => x.ReadAt).IsRequired(false);
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.Message).WithMany(m => m.ReadReceipts).HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatPinnedMessage>(e =>
        {
            e.HasIndex(x => new { x.RoomId, x.MessageId }).IsUnique();
            e.HasIndex(x => new { x.RoomId, x.PinnedAt });
            e.HasOne(x => x.Room).WithMany(r => r.PinnedMessages).HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Message).WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.PinnedByUser).WithMany().HasForeignKey(x => x.PinnedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ChatSavedMessage>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.MessageId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.SavedAt });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Message).WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatSticker>(e =>
        {
            e.Property(x => x.StorageServer).HasMaxLength(100);
            e.Property(x => x.StoragePath).HasMaxLength(500);
            e.HasIndex(x => x.IsOfficial);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<UserSticker>(e =>
        {
            e.HasKey(x => new { x.UserId, x.StickerId });
            e.HasIndex(x => new { x.UserId, x.AddedAt });
            e.HasIndex(x => x.StickerId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Sticker).WithMany().HasForeignKey(x => x.StickerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<StickerUsage>(e =>
        {
            e.HasKey(x => new { x.UserId, x.StickerKey });
            e.Property(x => x.StickerKey).HasMaxLength(80);
            e.HasIndex(x => new { x.UserId, x.LastUsedAt });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<UserBlock>(e =>
        {
            e.HasKey(x => new { x.UserId, x.BlockedUserId });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.BlockedUser).WithMany().HasForeignKey(x => x.BlockedUserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatGroupAvatar>(e =>
        {
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(40);
        });

        b.Entity<ChatRoomUserSettings>(e =>
        {
            e.HasKey(x => new { x.UserId, x.RoomId });
            e.Property(x => x.ReadReceiptsEnabled).HasDefaultValue(true);
            e.HasIndex(x => new { x.UserId, x.IsArchived });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Room).WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatMention>(e =>
        {
            e.HasIndex(x => new { x.MessageId, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => new { x.NotifiedAt, x.NextAttemptAt }).HasFilter("\"NotifiedAt\" IS NULL");
            e.HasOne(x => x.Message).WithMany(m => m.Mentions).HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChatMembershipAudit>(e =>
        {
            e.HasIndex(x => new { x.RoomId, x.CreatedAt, x.Id });
            e.Property(x => x.Action).HasMaxLength(32);
            e.Property(x => x.OldValue).HasMaxLength(200);
            e.Property(x => x.NewValue).HasMaxLength(200);
            e.HasOne(x => x.Room).WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Actor).WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.TargetUser).WithMany().HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Restrict);
        });

        // Mail entities (use FQN to avoid 'Mail' namespace shadowing from sibling folder IPop.Infrastructure.Mail)
        b.Entity<IPop.Core.Entities.Mail>(e =>
        {
            e.HasIndex(x => new { x.SenderId, x.Status, x.CreatedAt });
            e.HasIndex(x => new { x.Status, x.ScheduledAt });
            e.HasIndex(x => new { x.ThreadRootId, x.ThreadCount });
            e.HasIndex(x => new { x.InReplyToId, x.CreatedAt });
            e.Property(x => x.Subject).HasMaxLength(500);
            e.Property(x => x.Importance).HasMaxLength(16).HasDefaultValue("normal");
            e.HasOne(x => x.Sender).WithMany().HasForeignKey(x => x.SenderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.InReplyTo).WithMany().HasForeignKey(x => x.InReplyToId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.ThreadRoot).WithMany().HasForeignKey(x => x.ThreadRootId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<MailRecipient>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Folder, x.CreatedAt });
            e.HasIndex(x => new { x.UserId, x.Folder, x.IsPinned, x.CreatedAt });
            e.HasIndex(x => new { x.MailId, x.UserId }).IsUnique();
            e.HasIndex(x => x.DeliveredAt);
            e.Property(x => x.RecipientType).HasMaxLength(8);
            e.Property(x => x.Folder).HasMaxLength(16);
            e.HasOne(x => x.Mail).WithMany(m => m.Recipients).HasForeignKey(x => x.MailId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<MailGroup>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(120);
            e.HasIndex(x => x.OwnerId);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MailGroupMember>(e =>
        {
            e.HasKey(x => new { x.GroupId, x.UserId });
            e.HasOne(x => x.Group).WithMany(g => g.Members).HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MailNotifyJob>(e =>
        {
            e.HasIndex(x => new { x.DoneAt, x.NextAttemptAt });
            e.Property(x => x.LastError).HasMaxLength(1000);
        });

        b.Entity<MailAttachment>(e =>
        {
            e.HasIndex(x => x.MailId);
            e.HasIndex(x => new { x.MailId, x.SortOrder });
            e.HasOne(x => x.Mail).WithMany(m => m.Attachments).HasForeignKey(x => x.MailId).IsRequired(false).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MailInlineImage>(e =>
        {
            e.HasKey(x => new { x.MailId, x.AttachmentId });
            e.HasIndex(x => x.AttachmentId);
            e.HasOne<IPop.Core.Entities.Mail>().WithMany().HasForeignKey(x => x.MailId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Attachment>().WithMany().HasForeignKey(x => x.AttachmentId).OnDelete(DeleteBehavior.Cascade);
        });

        // Surat Lanjutan (Fase 3)
        b.Entity<MailLabel>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Name }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Color).HasMaxLength(9);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        MailTagModel.Configure(b);
        NotificationFocusModel.Configure(b);
        b.Entity<MailLabelAssignment>(e =>
        {
            e.HasIndex(x => new { x.LabelId, x.MailId }).IsUnique();
            e.HasIndex(x => x.MailId);
            e.HasOne(x => x.Label).WithMany(l => l.Assignments).HasForeignKey(x => x.LabelId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Mail).WithMany().HasForeignKey(x => x.MailId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MailRule>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.IsEnabled });
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.SenderContains).HasMaxLength(200);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Label).WithMany().HasForeignKey(x => x.LabelId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MailTemplate>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Name }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Subject).HasMaxLength(500);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MailAutoReplySetting>(e =>
        {
            e.HasIndex(x => x.UserId).IsUnique();
            e.Property(x => x.Message).HasMaxLength(2000);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // Projects entities
        b.Entity<Project>(e =>
        {
            e.HasIndex(x => x.Year);
            e.HasIndex(x => x.OwnerId);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.IsActive);
            e.HasIndex(x => new { x.Year, x.Status });
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(4000);
            e.Property(x => x.Color).HasMaxLength(16).HasDefaultValue("#2E9E5B");
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Risk).HasMaxLength(2000);
            e.Property(x => x.Obstacle).HasMaxLength(2000);
            e.Property(x => x.Health).HasMaxLength(16);
            e.Property(x => x.TabsJson).HasMaxLength(1000);
            e.Property(x => x.Goal).HasMaxLength(1000);
            e.Property(x => x.Lessons).HasMaxLength(2000);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ProjectStatusOption>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.SortOrder });
            e.Property(x => x.Label).HasMaxLength(40).IsRequired();
            e.Property(x => x.Color).HasMaxLength(16);
            e.Property(x => x.Stage).HasMaxLength(16);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        // Rencana & Laporan (Fase 4)
        b.Entity<ProjectStatusSet>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(60);
            e.Property(x => x.StatusesJson).HasMaxLength(4000);
            e.HasIndex(x => x.OwnerId);
            e.HasIndex(x => x.DepartmentId);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ProjectTaskChecklistItem>(e =>
        {
            e.Property(x => x.Text).HasMaxLength(300);
            e.HasIndex(x => new { x.TaskId, x.SortOrder });
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ProjectTemplate>(e =>
        {
            e.HasIndex(x => new { x.IsActive, x.Name });
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(1000);
            e.HasOne(x => x.SourceProject).WithMany().HasForeignKey(x => x.SourceProjectId).OnDelete(DeleteBehavior.SetNull);
            // Rows from before visibility existed were listed to everyone; the default keeps that.
            e.Property(x => x.Visibility).HasMaxLength(16).HasDefaultValue(ProjectTemplateVisibility.Everyone);
            e.Property(x => x.Icon).HasMaxLength(40);
            e.Property(x => x.Color).HasMaxLength(16);
            e.Property(x => x.Category).HasMaxLength(40);
            e.Property(x => x.StatusesJson).HasMaxLength(2000);
            e.Property(x => x.TabsJson).HasMaxLength(1000);
            e.Property(x => x.RolesJson).HasMaxLength(2000);
            e.Property(x => x.AutomationsJson).HasMaxLength(2000);
            e.Property(x => x.FieldsJson).HasMaxLength(8000);
            e.Property(x => x.RulesJson).HasMaxLength(4000);
            e.HasIndex(x => x.CreatedById);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ProjectTemplateGroup>(e =>
        {
            e.HasIndex(x => new { x.TemplateId, x.SortOrder });
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Color).HasMaxLength(16);
            e.HasOne(x => x.Template).WithMany(t => t.Groups).HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectTemplateMilestone>(e =>
        {
            e.HasIndex(x => new { x.TemplateId, x.SortOrder });
            e.Property(x => x.Title).HasMaxLength(300);
            e.HasOne(x => x.Template).WithMany(t => t.Milestones).HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectTemplateTask>(e =>
        {
            e.HasIndex(x => new { x.TemplateId, x.SortOrder });
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Description).HasMaxLength(2000);
            e.Property(x => x.Priority).HasMaxLength(32);
            e.Property(x => x.AssigneeNiks).HasMaxLength(2000);
            e.Property(x => x.RoleKey).HasMaxLength(40);
            e.Property(x => x.RecurrenceRule).HasMaxLength(200);
            e.HasOne(x => x.Template).WithMany(t => t.Tasks).HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectMilestone>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.DueDate });
            e.Property(x => x.Title).HasMaxLength(300);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ProjectMilestoneTask>(e =>
        {
            e.HasKey(x => new { x.MilestoneId, x.TaskId });
            e.HasIndex(x => x.TaskId);
            e.HasOne(x => x.Milestone).WithMany(m => m.LinkedTasks).HasForeignKey(x => x.MilestoneId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            // A soft-deleted task drops out of its milestones' progress.
            e.HasQueryFilter(x => x.Task.DeletedAt == null);
        });

        b.Entity<ProjectMember>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Role).HasMaxLength(32);
            e.HasOne(x => x.Project).WithMany(p => p.Members).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectGroup>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.SortOrder });
            e.HasIndex(x => new { x.Id, x.ProjectId }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Color).HasMaxLength(16);
            e.HasOne(x => x.Project).WithMany(p => p.Groups).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectTask>(e =>
        {
            e.HasIndex(x => x.ProjectId);
            e.HasIndex(x => x.ParentTaskId);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.DueDate);
            e.HasIndex(x => new { x.ProjectId, x.Status, x.SortOrder });
            e.HasIndex(x => new { x.ProjectId, x.GroupId });
            e.HasOne(x => x.Group).WithMany(g => g.Tasks)
                .HasForeignKey(x => new { x.GroupId, x.ProjectId })
                .HasPrincipalKey(g => new { g.Id, g.ProjectId }).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.ConstraintType).HasMaxLength(8);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Description).HasMaxLength(4000);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Priority).HasMaxLength(32);
            e.Property(x => x.Dependencies).HasMaxLength(2000);
            e.Property(x => x.RecurrenceRule).HasMaxLength(200);
            e.HasOne(x => x.Project).WithMany(p => p.Tasks).HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.ParentTask).WithMany(t => t.Subtasks).HasForeignKey(x => x.ParentTaskId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
            // Deleted tasks wait in the bin for Undo; every normal query skips them.
            e.HasQueryFilter(x => x.DeletedAt == null);
            e.HasIndex(x => x.DeleteBatchId);
            e.HasOne(x => x.StatusOption).WithMany().HasForeignKey(x => x.StatusOptionId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<ProjectForm>(e =>
        {
            e.HasIndex(x => x.ProjectId).IsUnique();
            e.Property(x => x.Title).HasMaxLength(120);
            e.Property(x => x.Intro).HasMaxLength(500);
            e.Property(x => x.AudienceScope).HasMaxLength(16);
            e.Property(x => x.QuestionsJson).HasMaxLength(4000);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectFormSubmission>(e =>
        {
            e.HasIndex(x => new { x.FormId, x.SubmitterId, x.CreatedAt });
            e.HasIndex(x => x.TaskId);
            e.HasOne(x => x.Form).WithMany().HasForeignKey(x => x.FormId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectAutomation>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.Kind }).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.ConfigJson).HasMaxLength(1000);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectBaseline>(e =>
        {
            e.HasIndex(x => x.ProjectId);
            e.Property(x => x.Name).HasMaxLength(60);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ProjectBaselineTask>(e =>
        {
            e.HasKey(x => new { x.BaselineId, x.TaskId });
            e.HasOne(x => x.Baseline).WithMany(x => x.Tasks).HasForeignKey(x => x.BaselineId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectTaskDependency>(e =>
        {
            e.HasKey(x => new { x.TaskId, x.DependsOnTaskId });
            e.HasIndex(x => x.DependsOnTaskId);
            e.Property(x => x.LinkType).HasMaxLength(2).HasDefaultValue("FS");
            e.Property(x => x.LagDays).HasDefaultValue(0);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.DependsOn).WithMany().HasForeignKey(x => x.DependsOnTaskId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectSavedView>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.OwnerId });
            e.Property(x => x.Name).HasMaxLength(40);
            e.Property(x => x.StateJson).HasMaxLength(2000);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<TaskTimeEntry>(e =>
        {
            e.HasIndex(x => x.TaskId);
            e.HasIndex(x => new { x.UserId, x.StartedAt });
            // One running timer per user; starting another stops the first in the same transaction.
            e.HasIndex(x => x.UserId).IsUnique().HasFilter("\"EndedAt\" IS NULL").HasDatabaseName("IX_TaskTimeEntries_UserId_Running");
            e.Property(x => x.Note).HasMaxLength(200);
            e.Property(x => x.Source).HasMaxLength(16);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            // Entries of a soft-deleted task stay hidden with it.
            e.HasQueryFilter(x => x.Task.DeletedAt == null);
        });

        b.Entity<ProjectField>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.SortOrder });
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Type).HasMaxLength(16);
            e.Property(x => x.OptionsJson).HasMaxLength(4000);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ProjectTaskFieldValue>(e =>
        {
            e.HasIndex(x => new { x.ProjectTaskId, x.ProjectFieldId }).IsUnique();
            e.HasIndex(x => x.ProjectFieldId);
            e.Property(x => x.Value).HasMaxLength(2048);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.ProjectTaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Field).WithMany(f => f.Values).HasForeignKey(x => x.ProjectFieldId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectTaskComment>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.CreatedAt });
            e.Property(x => x.Content).HasMaxLength(4000);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentCommentId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ProjectTaskActivity>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.CreatedAt });
            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.OldValue).HasMaxLength(500);
            e.Property(x => x.NewValue).HasMaxLength(500);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Actor).WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ProjectTaskAttachment>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.CreatedAt });
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.SynologyServer).HasMaxLength(32);
            e.Property(x => x.SynologyPath).HasMaxLength(1024);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.UploadedBy).WithMany().HasForeignKey(x => x.UploadedById).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ProjectTaskFile>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.CreatedAt });
            e.HasIndex(x => x.AttachmentId).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(16);
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Attachment).WithMany().HasForeignKey(x => x.AttachmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.UploadedBy).WithMany().HasForeignKey(x => x.UploadedById).OnDelete(DeleteBehavior.Restrict);
            // Files of a soft-deleted task stay hidden with it (same as time entries).
            e.HasQueryFilter(x => x.Task.DeletedAt == null);
        });

        b.Entity<ProjectTaskReminder>(e =>
        {
            e.HasIndex(x => new { x.TaskId, x.SentAt });
            e.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ProjectTaskAssignee>(e =>
        {
            e.HasKey(x => new { x.TaskId, x.UserId });            e.HasIndex(x => x.UserId);
            e.Property(x => x.Role).HasMaxLength(32);
            e.HasOne(x => x.Task).WithMany(t => t.Assignees).HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ipop-21 PERFECTION: ProjectRoom (chat room per project) + WorkCalendarEntry
        b.Entity<ProjectRoom>(e =>
        {
            e.HasKey(x => x.ProjectId);
            e.HasIndex(x => x.RoomId).IsUnique();
            e.HasOne(x => x.Project).WithOne().HasForeignKey<ProjectRoom>(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Room).WithOne().HasForeignKey<ProjectRoom>(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<WorkCalendarEntry>(e =>
        {
            e.HasIndex(x => new { x.ProjectId, x.Date }).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
        });

        // Notification Gateway entities
        b.Entity<NotificationGatewayClient>(e =>
        {
            e.HasIndex(x => x.ClientId).IsUnique();
            e.Property(x => x.ClientId).HasMaxLength(80);
            e.Property(x => x.SecretHash).HasMaxLength(200);
            e.Property(x => x.AllowedIps).HasMaxLength(400);
            e.Property(x => x.AllowedEventTypes).HasMaxLength(400);
        });

        b.Entity<NotificationRequest>(e =>
        {
            e.HasIndex(x => new { x.ClientId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => new { x.Priority, x.Status, x.CreatedAt });
            e.Property(x => x.IdempotencyKey).HasMaxLength(120);
            e.Property(x => x.Priority).HasMaxLength(16);
            e.Property(x => x.EventType).HasMaxLength(64);
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Body).HasMaxLength(4000);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.TargetEmployeeNik).HasMaxLength(64);
            e.Property(x => x.TargetRole).HasMaxLength(64);
            e.HasOne(x => x.Client).WithMany(c => c.Requests).HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<NotificationDelivery>(e =>
        {
            e.HasIndex(x => new { x.RequestId, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => new { x.UserId, x.SnoozedUntil });
            // The 08:00 and 13:00 summary (NotificationDigestWorker) asks for a few days of quiet rows, every minute of those hours.
            e.HasIndex(x => x.DeliveredAt).HasFilter("\"QuietReason\" IS NOT NULL AND \"DoneAt\" IS NULL");
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Channel).HasMaxLength(16);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasOne(x => x.Request).WithMany(r => r.Deliveries).HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        // Preferensi notifikasi (Fase 4): satu baris per pengguna.
        b.Entity<NotificationPreference>(e =>
        {
            e.HasIndex(x => x.UserId).IsUnique();
            e.Property(x => x.QuietStart).HasMaxLength(5);
            e.Property(x => x.QuietEnd).HasMaxLength(5);
            e.Property(x => x.MutedTypes).HasMaxLength(500);
            e.Property(x => x.PushShowPreview).HasDefaultValue(true);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // Web Push: one row per browser; the endpoint identifies it.
        b.Entity<PushSubscription>(e =>
        {
            e.HasIndex(x => x.Endpoint).IsUnique();
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Endpoint).HasMaxLength(1000);
            e.Property(x => x.P256dh).HasMaxLength(200);
            e.Property(x => x.Auth).HasMaxLength(100);
            e.Property(x => x.Label).HasMaxLength(200);
            e.Property(x => x.ApiBase).HasMaxLength(300);
            e.Property(x => x.ClientIp).HasMaxLength(64);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PushJob>(e =>
        {
            e.HasIndex(x => new { x.ExpandedAt, x.NextAttemptAt });
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.Kind, x.RefId });   // "does this message already have a push intent" (chat replay)
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.EventType).HasMaxLength(100);
            e.Property(x => x.Priority).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.LastError).HasMaxLength(64);
        });
        b.Entity<PushDelivery>(e =>
        {
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => new { x.SubscriptionId, x.CreatedAt });
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => new { x.JobId, x.UserId, x.Kind, x.Key });
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Key).HasMaxLength(64);
            e.Property(x => x.Provider).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Code).HasMaxLength(32);
            e.Property(x => x.DeviceOutcome).HasMaxLength(40);
            e.Property(x => x.DeviceDetail).HasMaxLength(500);
            e.HasOne(x => x.Job).WithMany(j => j.Deliveries).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        // Kalender & Rapat
        b.Entity<Meeting>(e =>
        {
            e.HasIndex(x => x.StartAt);
            e.HasIndex(x => x.OrganizerId);
            e.HasIndex(x => x.RoomId);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.Property(x => x.Agenda).HasMaxLength(4000);
            e.Property(x => x.RoomPassword).HasMaxLength(6);
            e.Property(x => x.RoomPasswordPrevious).HasMaxLength(6);
            e.Property(x => x.MeetingCode).HasMaxLength(9);
            // NULLs never clash (PostgreSQL and SQLite), so only hall-room bookings take part.
            e.HasIndex(x => x.MeetingCode).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(16);
            // Existing rows become Busy only, so no old title turns public on rollout.
            e.Property(x => x.Visibility).HasMaxLength(8).HasDefaultValue(CalendarVisibility.Busy);
            e.HasOne(x => x.Organizer).WithMany().HasForeignKey(x => x.OrganizerId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<MeetingAttendee>(e =>
        {
            e.HasIndex(x => new { x.MeetingId, x.UserId }).IsUnique();
            e.Property(x => x.RsvpStatus).HasMaxLength(16);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasOne(x => x.Meeting).WithMany(m => m.Attendees).HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CalendarEvent>(e =>
        {
            e.HasIndex(x => x.StartAt);
            e.HasIndex(x => x.OwnerId);
            e.HasIndex(x => x.RoomId);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Type).HasMaxLength(16);
            e.Property(x => x.Location).HasMaxLength(300);
            e.Property(x => x.Link).HasMaxLength(1000);
            e.Property(x => x.Notes).HasMaxLength(4000);
            e.Property(x => x.Visibility).HasMaxLength(8).HasDefaultValue(CalendarVisibility.Busy);
            e.Property(x => x.Recurrence).HasMaxLength(120);
            e.HasIndex(x => x.SeriesId);
            e.Property(x => x.Source).HasMaxLength(32);
            e.Property(x => x.ExternalId).HasMaxLength(512);
            e.Property(x => x.ExternalUrl).HasMaxLength(500);
            e.Property(x => x.ExternalPeople).HasMaxLength(8000);
            e.Property(x => x.IsFree).HasDefaultValue(false);
            e.HasIndex(x => new { x.Source, x.ExternalId, x.OwnerId }).IsUnique().HasFilter("\"Source\" IS NOT NULL");
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Meeting).WithMany().HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<CalendarSettings>(e =>
        {
            e.HasKey(x => x.UserId);
            e.Property(x => x.DefaultVisibility).HasMaxLength(8);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CalendarSubscription>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.TargetUserId }).IsUnique();
            e.Property(x => x.Color).HasMaxLength(8);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.TargetUser).WithMany().HasForeignKey(x => x.TargetUserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CalendarDelegate>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.DelegateId }).IsUnique();
            e.HasIndex(x => x.DelegateId);
            e.Property(x => x.Level).HasMaxLength(8);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Delegate).WithMany().HasForeignKey(x => x.DelegateId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CompanyHoliday>(e =>
        {
            e.HasIndex(x => x.Date);
            e.Property(x => x.Title).HasMaxLength(120);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Source).HasMaxLength(16).HasDefaultValue("manual");
            e.Property(x => x.ExternalUid).HasMaxLength(256);
            e.Property(x => x.IsHidden).HasDefaultValue(false);
            e.HasIndex(x => x.SiteId);
            e.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<CalendarGroupShare>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.DepartmentId, x.RoomId }).IsUnique();
            e.HasIndex(x => x.DepartmentId);
            e.HasIndex(x => x.RoomId);
            e.Property(x => x.Level).HasMaxLength(8);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Department).WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Room).WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MeetingReminder>(e =>
        {
            e.HasIndex(x => new { x.SendAt, x.SentAt });
            e.HasOne(x => x.Meeting).WithMany().HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsPost>(e =>
        {
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.Type);
            e.HasIndex(x => x.IsPinned);
            e.HasIndex(x => new { x.Status, x.PublishAt });
            e.HasIndex(x => new { x.Type, x.Status, x.CreatedAt });
            e.Property(x => x.Type).HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Body).HasMaxLength(20000);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.RejectionReason).HasMaxLength(2000);
            e.Property(x => x.BodyFormat).HasMaxLength(16).HasDefaultValue("plain");
            e.Property(x => x.CoverMode).HasMaxLength(16).HasDefaultValue("auto");
            e.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Approver).WithMany().HasForeignKey(x => x.ApproverId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<NewsVideo>(e =>
        {
            e.HasIndex(x => x.NewsPostId).IsUnique();
            e.HasIndex(x => x.PopupUntil);
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.ContentType).HasMaxLength(127);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.LocalPath).HasMaxLength(500);
            e.Property(x => x.NasPath).HasMaxLength(1000);
            e.Property(x => x.ThumbnailPath).HasMaxLength(500);
            e.HasOne(x => x.NewsPost).WithOne().HasForeignKey<NewsVideo>(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsVideoView>(e =>
        {
            e.HasKey(x => new { x.NewsVideoId, x.UserId });
            e.HasOne(x => x.NewsVideo).WithMany(v => v.Views).HasForeignKey(x => x.NewsVideoId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsTarget>(e =>
        {
            e.HasIndex(x => x.NewsPostId);
            e.HasIndex(x => new { x.Kind, x.Value });
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.Value).HasMaxLength(200);
            e.HasOne(x => x.NewsPost).WithMany(p => p.Targets).HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsAcknowledgement>(e =>
        {
            e.HasKey(x => new { x.NewsPostId, x.UserId });
            e.HasOne(x => x.NewsPost).WithMany(p => p.Acknowledgements).HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<NewsAudit>(e =>
        {
            e.HasIndex(x => new { x.NewsPostId, x.CreatedAt, x.Id });
            e.Property(x => x.Action).HasMaxLength(32);
            e.Property(x => x.Detail).HasMaxLength(2000);
            e.HasOne(x => x.NewsPost).WithMany(p => p.Audits).HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Actor).WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<NewsComment>(e =>
        {
            e.HasIndex(x => new { x.NewsPostId, x.CreatedAt });
            e.Property(x => x.Body).HasMaxLength(2000);
            e.HasOne(x => x.NewsPost).WithMany().HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<NewsLike>(e =>
        {
            e.HasKey(x => new { x.NewsPostId, x.UserId });
            e.HasOne(x => x.NewsPost).WithMany().HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<NewsRead>(e =>
        {
            e.HasKey(x => new { x.NewsPostId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.NewsPost).WithMany().HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsBookmark>(e =>
        {
            e.HasKey(x => new { x.NewsPostId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.NewsPost).WithMany().HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsAttachment>(e =>
        {
            e.HasKey(x => new { x.NewsPostId, x.AttachmentId });
            e.HasIndex(x => x.AttachmentId);
            e.HasOne(x => x.NewsPost).WithMany(p => p.Attachments).HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Attachment).WithMany().HasForeignKey(x => x.AttachmentId).OnDelete(DeleteBehavior.Restrict);
        });

        // ── News composer: private drafts and their media/attachment references ──
        b.Entity<NewsComposerDraft>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.State, x.UpdatedAt });
            e.HasIndex(x => x.PostId);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.BodyFormat).HasMaxLength(16);
            e.Property(x => x.CoverMode).HasMaxLength(16);
            e.Property(x => x.Type).HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Body).HasMaxLength(20000);
            // Version is the compare-and-swap token: EF also treats it as the concurrency token so a
            // tracked save cannot slip past a concurrent one.
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            // A discarded draft never deletes its post; deleting a post discards the revision drafts.
            e.HasOne(x => x.Post).WithMany().HasForeignKey(x => x.PostId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsComposerMedia>(e =>
        {
            e.HasIndex(x => x.OwnerId);
            e.HasIndex(x => new { x.OwnerId, x.Kind, x.DeletedAt });
            e.HasIndex(x => x.AttachmentId);
            e.HasIndex(x => x.UploadDraftId);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.ContentType).HasMaxLength(127);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.LocalPath).HasMaxLength(500);
            e.Property(x => x.NasPath).HasMaxLength(1000);
            e.Property(x => x.ThumbnailPath).HasMaxLength(500);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Attachment).WithMany().HasForeignKey(x => x.AttachmentId).OnDelete(DeleteBehavior.SetNull);
            // Deleting a draft must not delete the asset: media lifetime belongs to the cleanup pass.
            e.HasOne(x => x.UploadDraft).WithMany().HasForeignKey(x => x.UploadDraftId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<NewsComposerDraftMedia>(e =>
        {
            e.HasKey(x => new { x.DraftId, x.MediaId });
            e.HasIndex(x => x.MediaId);
            e.Property(x => x.Role).HasMaxLength(16);
            e.HasOne(x => x.Draft).WithMany(d => d.Media).HasForeignKey(x => x.DraftId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Media).WithMany().HasForeignKey(x => x.MediaId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NewsComposerDraftAttachment>(e =>
        {
            e.HasKey(x => new { x.DraftId, x.AttachmentId });
            e.HasIndex(x => x.AttachmentId);
            e.HasOne(x => x.Draft).WithMany(d => d.Attachments).HasForeignKey(x => x.DraftId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Attachment).WithMany().HasForeignKey(x => x.AttachmentId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<NewsPostMedia>(e =>
        {
            e.HasKey(x => new { x.NewsPostId, x.MediaId });
            e.HasIndex(x => x.MediaId);
            e.Property(x => x.Role).HasMaxLength(16);
            e.HasOne(x => x.NewsPost).WithMany(p => p.Media).HasForeignKey(x => x.NewsPostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Media).WithMany().HasForeignKey(x => x.MediaId).OnDelete(DeleteBehavior.Cascade);
        });

        // Calls stub — pure signaling; no media transport this wave.
        b.Entity<CallRoom>(e =>
        {
            e.HasIndex(x => new { x.CreatorId, x.Status });
            e.HasIndex(x => x.Status);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Quality).HasMaxLength(8);
            e.Property(x => x.EndReason).HasMaxLength(16);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasOne(x => x.Creator).WithMany().HasForeignKey(x => x.CreatorId).OnDelete(DeleteBehavior.Restrict);
            // Group calls: one live call per chat group is looked up by (ChatRoomId, Status).
            e.HasIndex(x => new { x.ChatRoomId, x.Status });
            e.HasOne(x => x.ChatRoom).WithMany().HasForeignKey(x => x.ChatRoomId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<CallParticipant>(e =>
        {
            e.HasIndex(x => new { x.CallId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasOne(x => x.Call).WithMany(c => c.Participants).HasForeignKey(x => x.CallId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<CallHistory>(e =>
        {
            e.HasIndex(x => new { x.PerformerId, x.StartedAt });
            e.Property(x => x.Direction).HasMaxLength(8);
            e.Property(x => x.Result).HasMaxLength(16);
            e.HasOne(x => x.Call).WithMany().HasForeignKey(x => x.CallId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Performer).WithMany().HasForeignKey(x => x.PerformerId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<AppSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.ValueJson).HasColumnType("jsonb");
        });
        b.Entity<Attachment>(e =>
        {
            e.Property(x => x.Area).HasMaxLength(32);
            e.Property(x => x.FileName).HasMaxLength(255);
            e.Property(x => x.ContentType).HasMaxLength(127);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.HasIndex(x => new { x.Area, x.CreatedAt });
            e.HasOne(x => x.Uploader).WithMany().HasForeignKey(x => x.UploaderId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<EmailOutboxMessage>(e =>
        {
            e.ToTable("EmailOutbox");
            e.HasIndex(x => new { x.SentAt, x.NextAttemptAt });
            e.HasIndex(x => x.SupersedeKey);
            e.Property(x => x.FailureKind).HasMaxLength(20);
            e.Property(x => x.SupersedeKey).HasMaxLength(80);
        });
        b.Entity<PasswordResetToken>(e =>
        {
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NotePage>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Emoji).HasMaxLength(16);
            e.Property(x => x.Cover).HasMaxLength(16);
            e.Property(x => x.CoverPosY).HasDefaultValue(50);
            e.Property(x => x.Kind).HasMaxLength(8).HasDefaultValue("page");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.LockedById).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Accent).HasMaxLength(16);
            e.Property(x => x.Font).HasMaxLength(8);
            e.Property(x => x.SeedTemplate).HasMaxLength(16);
            e.Property(x => x.Excerpt).HasMaxLength(300);
            e.Property(x => x.PendingContributors).HasMaxLength(2000);
            e.Property(x => x.ImportSource).HasMaxLength(16);
            e.Property(x => x.ImportKey).HasMaxLength(80);
            e.HasIndex(x => new { x.OwnerId, x.DeletedAt });
            e.HasIndex(x => new { x.OwnerId, x.ImportKey });
            e.HasIndex(x => x.ParentId);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteUpdate>(e =>
        {
            e.HasIndex(x => x.PageId);
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteShare>(e =>
        {
            e.Property(x => x.Level).HasMaxLength(8);
            e.HasIndex(x => x.PageId);
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => x.RoomId);
            e.HasOne(x => x.Page).WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Room).WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteFavorite>(e =>
        {
            e.HasKey(x => new { x.UserId, x.PageId });
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteVisit>(e =>
        {
            e.HasKey(x => new { x.UserId, x.PageId });
            e.HasIndex(x => new { x.UserId, x.VisitedAt });
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteVersion>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Contributors).HasMaxLength(2000);
            e.Property(x => x.Origin).HasMaxLength(16);
            e.HasIndex(x => new { x.PageId, x.CreatedAt });
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteThread>(e =>
        {
            e.Property(x => x.Quote).HasMaxLength(300);
            e.Property(x => x.Anchor).HasMaxLength(2000);
            e.HasIndex(x => x.PageId);
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Comments).WithOne(x => x.Thread).HasForeignKey(x => x.ThreadId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteComment>(e =>
        {
            e.Property(x => x.Body).HasMaxLength(2000);
            e.HasIndex(x => new { x.ThreadId, x.CreatedAt });
            e.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteTemplate>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Emoji).HasMaxLength(16);
            e.Property(x => x.Accent).HasMaxLength(16);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Excerpt).HasMaxLength(300);
            e.HasIndex(x => new { x.OwnerId, x.CreatedAt });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteBoardTemplate>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(300);
            e.HasIndex(x => new { x.OwnerId, x.CreatedAt });
            e.HasIndex(x => new { x.Shared, x.CreatedAt });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteLibraryItem>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.HasIndex(x => new { x.OwnerId, x.CreatedAt });
            e.HasIndex(x => new { x.Shared, x.CreatedAt });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteView>(e =>
        {
            e.HasKey(x => new { x.PageId, x.UserId });
            e.HasIndex(x => new { x.PageId, x.LastViewedAt });
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteLink>(e =>
        {
            e.HasKey(x => new { x.FromPageId, x.ToPageId });
            e.HasIndex(x => x.ToPageId);
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.FromPageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.ToPageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteRecurrence>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Rule).HasMaxLength(200);
            e.HasIndex(x => x.PageId).IsUnique();
            e.HasIndex(x => new { x.Enabled, x.OwnerId });
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteTodoDue>(e =>
        {
            e.HasKey(x => new { x.PageId, x.ItemKey });
            e.Property(x => x.ItemKey).HasMaxLength(64);
            e.Property(x => x.Text).HasMaxLength(200);
            e.HasIndex(x => x.Due);
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteCommentReaction>(e =>
        {
            e.HasKey(x => new { x.CommentId, x.UserId, x.Emoji });
            e.Property(x => x.Emoji).HasMaxLength(16);
            e.HasOne(x => x.Comment).WithMany(c => c.Reactions).HasForeignKey(x => x.CommentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteAttachment>(e =>
        {
            e.HasKey(x => new { x.AttachmentId, x.PageId }); // one file can belong to several pages (pasted across pages)
            e.HasIndex(x => x.PageId);
            e.HasOne<NotePage>().WithMany().HasForeignKey(x => x.PageId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<NoteFilePreview>(e =>
        {
            e.HasKey(x => x.AttachmentId);   // one preview per file: a second viewer opening it at the same time cannot make another
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Error).HasMaxLength(64);
            e.HasIndex(x => x.ThumbAttachmentId);
        });
        b.Entity<SearchHistory>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.SearchedAt });
            e.Property(x => x.Query).HasMaxLength(200);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        // ── The Hub (docs/superpowers/specs/2026-11-21-the-hub-design.md) ──
        b.Entity<HubTopic>(e =>
        {
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Need).HasMaxLength(4000);
            e.Property(x => x.SolvedSummary).HasMaxLength(2000);
            e.HasIndex(x => x.LastActivityAt);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<HubMember>(e =>
        {
            e.HasKey(x => new { x.TopicId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubPost>(e =>
        {
            e.Property(x => x.Body).HasMaxLength(8000);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Event).HasMaxLength(24);
            e.Property(x => x.EventNote).HasMaxLength(500);
            e.HasIndex(x => new { x.TopicId, x.CreatedAt });
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<HubAsk>(e =>
        {
            e.Property(x => x.Question).HasMaxLength(500);
            e.HasIndex(x => new { x.ToUserId, x.AnsweredAt });
            e.HasIndex(x => x.TopicId);
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.ToUser).WithMany().HasForeignKey(x => x.ToUserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubAttachment>(e =>
        {
            e.HasKey(x => new { x.TopicId, x.AttachmentId });
            e.HasIndex(x => x.AttachmentId);
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubNote>(e =>
        {
            e.HasKey(x => new { x.PostId, x.UserId });
            e.HasOne<HubPost>().WithMany().HasForeignKey(x => x.PostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        // ── The Hub, Threads-style redesign (BIGIS 68) ──
        b.Entity<HubReaction>(e =>
        {
            e.HasKey(x => new { x.PostId, x.UserId, x.Emoji });
            e.Property(x => x.Emoji).HasMaxLength(16);
            e.HasOne<HubPost>().WithMany().HasForeignKey(x => x.PostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubAccessRequest>(e =>
        {
            e.Property(x => x.Reason).HasMaxLength(500);
            e.Property(x => x.Decision).HasMaxLength(16);
            e.HasIndex(x => new { x.TopicId, x.Decision });
            e.HasIndex(x => x.UserId);
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubResolutionPoint>(e =>
        {
            e.Property(x => x.Kind).HasMaxLength(8);
            e.Property(x => x.Text).HasMaxLength(2000);
            e.HasIndex(x => x.TopicId);
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubResolutionChange>(e =>
        {
            e.Property(x => x.Action).HasMaxLength(16);
            e.Property(x => x.Summary).HasMaxLength(400);
            e.Property(x => x.Before).HasMaxLength(4000);
            e.HasIndex(x => new { x.TopicId, x.At });
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HubAgreement>(e =>
        {
            e.HasKey(x => new { x.TopicId, x.UserId });
            e.HasOne<HubTopic>().WithMany().HasForeignKey(x => x.TopicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Ticket>(e =>
        {
            e.Property(x => x.Provider).HasMaxLength(16);
            e.Property(x => x.Origin).HasMaxLength(8);
            e.Property(x => x.ExternalRef).HasMaxLength(100);
            e.Property(x => x.IdeskTicketId).HasMaxLength(64);
            e.Property(x => x.TicketNumber).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.Priority).HasMaxLength(16);
            e.Property(x => x.Module).HasMaxLength(64);
            e.Property(x => x.ModuleName).HasMaxLength(200);
            e.Property(x => x.Category).HasMaxLength(64);
            e.Property(x => x.Title).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(5000);
            e.Property(x => x.Device).HasMaxLength(100);
            e.Property(x => x.Software).HasMaxLength(100);
            e.Property(x => x.CriticalReason).HasMaxLength(500);
            e.Property(x => x.HardwareType).HasMaxLength(100);
            e.Property(x => x.ScheduledDate).HasMaxLength(10);
            e.Property(x => x.ScheduledTime).HasMaxLength(5);
            e.Property(x => x.AssigneeName).HasMaxLength(200);
            e.Property(x => x.LastMessagePreview).HasMaxLength(200);
            e.Property(x => x.LastMessageSender).HasMaxLength(200);
            e.Property(x => x.Url).HasMaxLength(500);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => x.ExternalRef).IsUnique();
            e.HasIndex(x => x.IdeskTicketId).IsUnique();
            e.HasIndex(x => new { x.UserId, x.RemovedAt });
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TicketEvent>(e =>
        {
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.FromStatus).HasMaxLength(32);
            e.Property(x => x.ToStatus).HasMaxLength(32);
            e.Property(x => x.Assignee).HasMaxLength(200);
            e.Property(x => x.WebhookEventId).HasMaxLength(100);
            e.HasIndex(x => new { x.TicketId, x.OccurredAt });
            e.HasIndex(x => x.WebhookEventId).IsUnique();
            e.HasOne<Ticket>().WithMany().HasForeignKey(x => x.TicketId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TicketUserState>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TicketRefCounter>(e =>
        {
            e.HasKey(x => x.Year);
            e.Property(x => x.Year).ValueGeneratedNever();
        });
        b.Entity<IdeskWebhookReceipt>(e =>
        {
            e.HasKey(x => x.EventId);
            e.Property(x => x.EventId).HasMaxLength(100);
            e.HasIndex(x => x.ReceivedAt);
        });
    }
}
