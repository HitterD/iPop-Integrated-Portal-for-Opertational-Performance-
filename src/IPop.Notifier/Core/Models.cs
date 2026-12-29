namespace IPop.Notifier.Core;

/// What the server pushes on /hubs/notification "notificationReceived" (NotificationDeliveryState).
public sealed record Delivery(Guid RequestId, Guid UserId, string Status, string? Channel, int AttemptCount,
    DateTime? DeliveredAt, DateTime? ReadAt, DateTime? AcknowledgedAt,
    string? Title, string? Body, string? EventType, string? Priority, string? TargetUrl, Guid? ActorId = null, string? Sound = null,
    IReadOnlyList<string>? Tags = null, string? Level = null, string? TargetKey = null, string? Needs = null,
    DateTime? NeedsResolvedAt = null, DateTime? DoneAt = null, string? QuietReason = null, bool HideContent = false);

/// Chat toast ("desktopToast"): same shape as the browser's Web Push payload.
/// SenderId (1.5.0): who wrote it, so a leader's or VIP's chat opens a window instead of a toast.
public sealed record ToastPayload(string Kind, string Title, string Body, string? Url, string Tag, bool RequireInteraction = false, Guid? SenderId = null,
    Guid? MessageId = null);

/// One row of /api/notifications/v1/inbox.
public sealed record InboxItem(Guid Id, string Type, string Title, string Body, string Source, DateTime At, bool IsRead,
    string Priority, string? TargetUrl = null, DateTime? SnoozedUntil = null,
    Guid? ActorId = null, string? ActorName = null, string? EventType = null, string? Sound = null,
    IReadOnlyList<string>? Tags = null, string? Level = null, string? TargetKey = null, string? Needs = null,
    DateTime? NeedsResolvedAt = null, DateTime? DoneAt = null, string? QuietReason = null, bool HideContent = false,
    DateTime? NeedsUntil = null,
    // "quiet_hours" or "busy": only the push was held back. For the summary only, never a reason not to pop up.
    string? PushHeld = null);

public sealed record InboxPage(List<InboxItem> Items, int TotalCount, int UnreadCount, int Page, int PageSize);

/// A notification as the app handles it (live or caught up after being offline). Kind/Tier (1.5.0 priority inbox,
/// docs/notifier/PRIORITY-150.md) are filled by <see cref="Classified"/> with the current settings and leaders;
/// Leader = why the actor counts ("Manager", "BOD / GM level", "VIP"), null for everyone else.
public sealed record Notice(Guid Id, string Module, string EventType, string Title, string Body, string Priority, string? TargetUrl, DateTime At,
    Guid? ActorId = null, string? ActorName = null, string Kind = "system", string Tier = NotifierSettings.Msg, string? Leader = null)
{
    public bool NeedsAction => Tier == NotifierSettings.Act;

    /// The Id was made up by the app (a live chat toast carries no request id): the popup looks up the conversation's
    /// inbox row before it snoozes or marks read.
    public bool Synthetic { get; init; }

    /// Brought back by the app when its snooze ended: being read already is no reason to close it.
    public bool Again { get; init; }

    /// The server sent sound "none": popup and toast as usual, no sound (also when it comes back after a snooze).
    public bool Silent { get; init; }
    /// The server sent sound "long" (URGENT mail): the sound plays twice.
    public bool Long { get; init; }
    /// The summary pop-up only: the quiet rows it stands for, so "Mark as read" marks exactly those.
    public IReadOnlyList<Guid>? DigestIds { get; init; }

    public bool UrgentMail => NotifierSettings.IsMailUrgent(Level, Tags);
    private bool IsMail => Module == "mail";
    public bool BreaksPause(bool breakThrough) => PopupPolicy.BreaksPause(EventType, NeedsAction, breakThrough, UrgentMail, IsMail, Leader is not null);
    public bool BreaksBusy(bool breakThrough) => PopupPolicy.BreaksBusy(EventType, NeedsAction, breakThrough, UrgentMail);
    public bool StraightToInbox => PopupPolicy.StraightToInbox(UrgentMail, IsMail, Leader is not null);

    // The server's focus fields (2026-12). All empty from an older server: everything as before.
    public IReadOnlyList<string>? Tags { get; init; }
    /// The tag that counts for me: "urgent" | "sign" | "kpi" | "info" (news and system notices say "info" too).
    public string? Level { get; init; }
    /// Rows with the same key are about the same thing (chat room, ticket, task…).
    public string? TargetKey { get; init; }
    public string? Needs { get; init; }
    public DateTime? NeedsResolvedAt { get; init; }
    public DateTime? DoneAt { get; init; }
    /// Why the server says "no pop-up".
    public string? QuietReason { get; init; }
    /// An automatic pop-up or toast says who or which app, not what; the popup page then reads no details.
    public bool HideContent { get; init; }

    /// Not for one the person snoozed: they asked for it to come back.
    public bool NoPopup => !Again && QuietRules.NoPopup(QuietReason, Level, Tags);
    public bool NoCatchUp => QuietRules.NoCatchUp(QuietReason, Level, Tags, EventType, Priority);

    /// As an automatic pop-up or toast may show it (<paramref name="hideAll"/> = the account's Hide content).
    public Notice Shielded(bool hideAll)
    {
        var (title, body, hidden) = QuietRules.Shown(EventType, TargetUrl, Title, Body, hideAll || HideContent);
        return this with { Title = title, Body = body, HideContent = hidden };
    }

    /// Module (icon + label) comes from the event type first: a system notice ("system.epop_import") stays "iPop"
    /// even when its link opens Mail.
    public static Notice From(Delivery d) => new(d.RequestId, NotifierSettings.ModuleOf(d.EventType), d.EventType ?? "system",
        d.Title ?? "iPop", d.Body ?? "", d.Priority ?? "normal", d.TargetUrl, (d.DeliveredAt ?? DateTime.UtcNow).ToUniversalTime(), d.ActorId)
        { Silent = NotifierSettings.IsSilent(d.Sound), Long = d.Sound == "long", Tags = d.Tags, Level = d.Level, TargetKey = d.TargetKey, Needs = d.Needs,
          NeedsResolvedAt = d.NeedsResolvedAt, DoneAt = d.DoneAt, QuietReason = d.QuietReason, HideContent = d.HideContent };

    public static Notice From(InboxItem i, string? eventType = null) => new(i.Id, ModuleOfInbox(i), eventType ?? EventTypeOfInbox(i), i.Title, i.Body,
        i.Priority, i.TargetUrl, i.At.ToUniversalTime(), i.ActorId, i.ActorName)
        { Silent = NotifierSettings.IsSilent(i.Sound), Long = i.Sound == "long", Tags = i.Tags, Level = i.Level, TargetKey = i.TargetKey, Needs = i.Needs,
          NeedsResolvedAt = i.NeedsResolvedAt, DoneAt = i.DoneAt, QuietReason = i.QuietReason, HideContent = i.HideContent };

    /// Kind and tier with these settings: a leader or VIP, an emergency, a mandatory memo or priority high always
    /// needs action (NotifierSettings.AlwaysAct); otherwise the kind's tier from Settings › Categories.
    /// An iDesk ticket assigned to me counts as Needs action only for its first 24 h (<paramref name="now"/> for tests).
    public Notice Classified(NotifierSettings s, Leaders? leaders, DateTime? now = null)
    {
        var kind = NotifierSettings.KindOf(EventType, Priority, TargetUrl);
        var leader = leaders?.ReasonFor(ActorId, s);
        var tier = s.TierFor(kind, EventType, Priority, leader is not null, At, now: now ?? DateTime.UtcNow,
            mailInfo: !Again && NotifierSettings.IsMailInfo(Level, Tags), mailUrgent: UrgentMail);
        return this with { Kind = kind, Tier = tier, Leader = leader };
    }

    /// The inbox only has a coarse type; a ticket chat message is recognisable by its link, and must stay one (iDesk
    /// toast with reply, "iDesk ticket chat" setting) when it comes back from the Inbox or a catch-up.
    private static string EventTypeOfInbox(InboxItem i)
    {
        // Servers since 1.5.0 send the full event type; older ones only the coarse module.
        if (!string.IsNullOrEmpty(i.EventType)) return i.EventType;
        var url = i.TargetUrl ?? "";
        // "/idesk/tickets/{id}#update" is a technician's status notification (assigned, reopened…), not a chat.
        if ((url.StartsWith("/idesk/tickets/") && !url.EndsWith("#update")) || (url.StartsWith("/tickets/") && url.EndsWith("#messages"))) return "ticket.message_created";
        return i.Type;
    }

    /// The inbox gives a coarse type; the target URL says more (an iDesk ticket is "system" there).
    private static string ModuleOfInbox(InboxItem i)
    {
        var url = i.TargetUrl ?? "";
        // Servers since 1.5.0 send the full event type: a meeting reminder linking to /calls?tab=rooms is still Calendar.
        var head = (i.EventType ?? "").Split('.', 2)[0].ToLowerInvariant();
        // A system notice is iPop's own, whatever it links to ("Your EPop history is in iPop Mail" → /mail).
        if (head == "system") return "system";
        if (head is "meeting" or "calendar") return "calendar";
        if (url.StartsWith("/tickets") || url.StartsWith("/idesk/tickets")) return "tickets";
        if (url.StartsWith("/calls?tab=scheduled") || url.StartsWith("/calls?tab=rooms&join") || url.StartsWith("/calendar")) return "calendar";
        if (url.StartsWith("/calls")) return "calls";
        if (url.StartsWith("/notes")) return "notes";
        if (url.StartsWith("/mail")) return "mail";
        if (url.StartsWith("/news")) return "news";
        if (url.StartsWith("/projects")) return "projects";
        if (url.StartsWith("/chat")) return "chat";
        return NotifierSettings.ModuleOf(i.Type == "project" ? "project" : i.Type);
    }
}
