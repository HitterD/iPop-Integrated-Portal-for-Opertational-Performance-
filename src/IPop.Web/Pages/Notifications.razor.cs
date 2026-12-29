using System.Runtime.CompilerServices;
using IPop.Application;
using IPop.Application.Notifications;
using IPop.Web.Components;
using IPop.Web.Components.Phone.Notifications;
using IPop.Web.Layout;
using IPop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace IPop.Web.Pages;

/// /notifications: one row per thing (GET /api/notifications/v1/groups). Loading is in .Inbox.cs, what a person does to a
/// row in .Marks.cs, menus and preferences in .Actions.cs, the preview in .Detail.cs.
public partial class Notifications
{
    [CascadingParameter] public MainLayout Layout { get; set; } = default!;

    private const int PageSize = 50;
    private const string JsModulePath = "./js/notif-page.js?v=20261223-w1";
    private List<NotificationItemDto> items = [];
    private HashSet<string> selectedKeys = [];
    private bool isLoading = true;
    private bool loadFailed;
    private int unreadCount, needsCount, snoozedCount;
    private Dictionary<string, int> unreadByCategory = [];
    private Dictionary<string, int> unreadByTag = [];
    private bool hasMore;
    private bool loadingMore;
    private string categoryFilter = "all";
    private readonly HashSet<string> tagFilter = [];
    private bool selecting;
    private bool actionBusy;
    private bool suppressPrefsReload;
    private bool snoozeMenuOpen;
    private (double X, double Y)? snoozeMenuAt;
    private ContextMenu? snoozeMenu;
    private string searchQuery = "";
    private bool showPrefs;
    private bool quietHoursEnabled;
    private string quietStart = "22:00", quietEnd = "07:00";
    private string? quietDays;
    private bool allowImportant = true;
    private HashSet<string> mutedCategories = new(StringComparer.OrdinalIgnoreCase);
    private NotificationItemDto? selectedItem;
    private CancellationTokenSource? searchCts;
    private bool mDetail;
    private bool disposed;
    private DotNetObjectReference<Notifications>? mRef;
    private ElementReference root;
    private IJSObjectReference? module;

    // ── Phone list / preferences: same data and actions as the desktop panes ──
    private static readonly string[] PhoneViewIds = ["all", "unread", "needs"];
    private static readonly string[] PhoneOtherIds = ["mention", "chat", "mail", "tickets", "task", "meeting", "news", "system", "snoozed", "done"];

    private IReadOnlyList<IPop.Web.Components.Phone.SegmentItem> PhoneChips(IEnumerable<string> ids) => ids
        .Select(Cat)
        .Select(c => new IPop.Web.Components.Phone.SegmentItem(c.Id, c.Id == "news" ? "News" : c.Label, c.Id is "unread" or "needs" ? CountCategory(c.Id) : null))
        .ToList();

    private IReadOnlyList<PhoneTagChip> PhoneTagChips => TagNames
        .Select(t => new PhoneTagChip(t, TagColor(t), unreadByTag.GetValueOrDefault(t.ToLowerInvariant()), tagFilter.Contains(t))).ToList();

    private IReadOnlyList<PhoneNotifRow> PhoneRows => GroupedNotifications
        .SelectMany(g => g.Select(n => new PhoneNotifRow(n.Key, n.Category, IconOf(n), RowShown(n).Title, RowShown(n).Text, FormatTime(n.At),
            g.Key is "Today" or "Yesterday" ? g.Key : "Earlier", n.IsRead,
            IsSnoozed(n) ? $"Until {SnoozeLabel(n.SnoozedUntil!.Value)}" : null)
        {
            Tags = n.Tags.Select(t => (t, TagColor(t))).ToList(), Need = NeedOf(n)?.Text, NeedIcon = NeedOf(n)?.Icon,
            Updates = n.UpdateCount, New = n.IsRead ? 0 : NewCount(n), Source = SourceLine(n), IsDone = n.IsDone,
        }))
        .ToList();

    private IReadOnlyList<PhoneNotifCategory> PhoneCategories => NotificationCategories.All
        .Select(c => new PhoneNotifCategory(c.Id, c.Label, c.Icon, !mutedCategories.Contains(c.Id)))
        .ToList();

    private NotificationItemDto? Find(string key) => items.FirstOrDefault(x => x.Key == key);

    // ── Categories: shared with NotificationSettingsDialog via NotificationCategories ──
    private record CategoryDef(string Id, string Label, string Icon);
    private record CategoryGroup(string? Label, IReadOnlyList<CategoryDef> Items);
    private static readonly CategoryDef[] CategoryList =
    [
        new("all", "All", "inbox"),
        new("unread", "Unread", "circle-dot"),
        new("needs", "Needs action", "circle-alert"),
        .. NotificationCategories.All.Select(c => new CategoryDef(c.Id, c.Label, c.Icon)),
        new("snoozed", "Snoozed", "alarm-clock"),
        new("done", "Done", "circle-check"),
    ];
    private static CategoryDef Cat(string id) => CategoryList.First(c => c.Id == id);
    private static readonly CategoryGroup[] CategoryGroups =
    [
        new(null, [Cat("all"), Cat("unread"), Cat("needs"), Cat("mention")]),
        new("Apps", [Cat("chat"), Cat("mail"), Cat("tickets"), Cat("task"), Cat("meeting"), Cat("news"), Cat("system")]),
        new("Later", [Cat("snoozed"), Cat("done")]),
    ];

    private string CurrentCategoryTitle => CategoryList.FirstOrDefault(c => c.Id == categoryFilter)?.Label ?? "Notifications";
    private static string CategoryName(string id) => id switch
    {
        "mention" => "Mentions", "tickets" => "iDesk", "meeting" => "Meetings", "news" => "Memos & News",
        _ => CategoryList.FirstOrDefault(c => c.Id == id)?.Label ?? "System",
    };

    // ── The official mail tags, the only ones a notification carries (MailTagModel: same names and colours) ──
    private static readonly string[] TagNames = ["URGENT", "SIGN", "KPI", "INFO"];
    internal static string TagColor(string tag) => tag.ToUpperInvariant() switch
    {
        "URGENT" => "#e5372b", "SIGN" => "#2e9e5b", "KPI" => "#3a86c8", _ => "#6f8290",
    };

    private string ListSummary
    {
        get
        {
            if (isLoading && items.Count == 0) return "Loading…";
            if (loadFailed) return "Not up to date";
            if (items.Count == 0) return "Nothing here";
            var plain = tagFilter.Count == 0 && string.IsNullOrWhiteSpace(searchQuery);
            var unread = plain && categoryFilter == "all" ? unreadCount
                : plain && categoryFilter is not ("needs" or "done" or "snoozed") ? CountCategory(categoryFilter)
                : items.Count(i => !i.IsRead);
            var total = hasMore ? "Newest first" : items.Count == 1 ? "1 notification" : $"{items.Count} notifications";
            return unread > 0 && categoryFilter is not ("unread" or "snoozed" or "done") ? $"{total} · {unread} unread" : total;
        }
    }

    /// The phone's line under the title and the shell's subtitle: never "All caught up" when the list could not be read.
    private string UnreadLine => isLoading && items.Count == 0 && unreadCount == 0 ? "Loading…"
        : loadFailed ? "Not up to date"
        : unreadCount == 0 ? "All caught up" : $"{unreadCount} unread";

    private (string Icon, string Title, string Text) EmptyState
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(searchQuery)) return ("search", "No results", $"Nothing matches “{searchQuery.Trim()}” in {CurrentCategoryTitle}.");
            if (tagFilter.Count > 0) return ("hash", $"Nothing tagged {string.Join(", ", TagNames.Where(tagFilter.Contains))}", "Clear the tag filter to see the rest.");
            return categoryFilter switch
            {
                "needs" => ("circle-check", "Nothing needs you right now", "Replies, signatures, invitations and tasks due today show up here."),
                "done" => ("circle-check", "Nothing done yet", "Notifications you finish stay here for 90 days."),
                "unread" => ("mail-open", "All caught up", "You’ve read everything."),
                "snoozed" => ("alarm-clock", "Nothing snoozed", "Snoozed notifications wait here until their time comes."),
                "all" => ("bell", "All caught up", "New messages, tickets and meetings show up here and in the iPop Notifier."),
                _ => (Cat(categoryFilter).Icon, "All caught up", $"Nothing from {CurrentCategoryTitle} right now."),
            };
        }
    }

    private string DndLabel => quietHoursEnabled ? $"On · {quietStart} – {quietEnd}" : "Off";

    private static bool IsSnoozed(NotificationItemDto n) => n.SnoozedUntil is { } s && s > DateTime.UtcNow;

    private static string SnoozeLabel(DateTime utc)
    {
        var local = utc.Kind == DateTimeKind.Local ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
        if (local.Date == DateTime.Today) return $"today {local:HH:mm}";
        if (local.Date == DateTime.Today.AddDays(1)) return $"tomorrow {local:HH:mm}";
        return local.ToString("ddd d MMM, HH:mm");
    }

    // ---- What each row / the detail shows ----

    /// Passcodes and passwords are not shown in the list (owner, 2026-12-23); the preview has a Show button.
    internal static string Masked(string text, bool title = false) => title ? PasscodeMask.Title(text) : PasscodeMask.Body(text);

    /// A row's title and text as lists show them. Worked out once for a loaded row, however often the page renders;
    /// a changed row is a new record and is worked out again.
    internal static RowText RowShown(NotificationItemDto n) => shownRows.GetValue(n, static row => new(
        Masked(RowTitle(row), title: true),
        Masked(row.Category == "mail" ? WithoutTagLabels(row.Body, row.Tags) : NotificationPreview.Of(row.Body, row.TargetUrl))));

    internal sealed record RowText(string Title, string Text);
    private static readonly ConditionalWeakTable<NotificationItemDto, RowText> shownRows = new();

    /// "[URGENT] Boiler alarm" reads "Boiler alarm" where the tag already stands as a chip beside it.
    private static string WithoutTagLabels(string subject, IReadOnlyList<string> tags)
    {
        var text = subject.TrimStart();
        while (tags.FirstOrDefault(t => text.StartsWith($"[{t}]", StringComparison.OrdinalIgnoreCase)) is { } tag)
            text = text[(tag.Length + 2)..].TrimStart();
        return text.Length == 0 ? subject : text;
    }

    /// A mail notification reads "subject — start of the text" (MailService).
    private static (string Subject, string Start) MailParts(NotificationItemDto n)
    {
        var at = n.Body.IndexOf(" — ", StringComparison.Ordinal);
        return at < 0 ? (WithoutTagLabels(n.Body, n.Tags), "") : (WithoutTagLabels(n.Body[..at], n.Tags), n.Body[(at + 3)..]);
    }

    /// What the row still waits for, in words.
    private static (string Text, string Icon)? NeedOf(NotificationItemDto n) => n.IsDone ? null : n.Needs switch
    {
        "urgent" => ("Needs action", "circle-alert"),
        "sign" => ("Signature needed", "pen-line"),
        "rsvp" => ("Response needed", "calendar-check"),
        "ack" => ("Confirm reading", "book-open-check"),
        "task" => (DueText(n), "calendar-clock"),
        "call" => ("Missed call", "phone-missed"),
        "download" => (n.NeedsUntil is { } until ? $"Download by {until.ToLocalTime():d MMM}" : "Download your copy", "download"),
        "reply" => n.HasMention ? ("Mentioned you", "at-sign") : ("Reply needed", "reply"),
        _ => null,
    };

    private static string DueText(NotificationItemDto n) => n.At.Date != DateTime.Today ? "Task due"
        : n.EventType switch { "project.task_due_today" => "Due today", "project.task_due_tomorrow" => "Due tomorrow", _ => "Task due" };

    internal static string IconOf(NotificationItemDto n)
    {
        var e = n.EventType.ToLowerInvariant();
        var u = n.TargetUrl ?? "";
        return n.Category switch
        {
            "mention" => "at-sign",
            "chat" => e == "chat.emergency" ? "siren" : n.RoomType == "group" ? "users" : "message-circle",
            "mail" => "mail",
            "tickets" => e is "ticket.resolved" or "ticket.closed" || n.Body.Contains("Confirmed as fixed") || n.Body.Contains("closed.") ? "circle-check-big" : "life-buoy",
            "task" => "kanban",
            "meeting" => e == "call.missed" ? "phone-missed" : e.StartsWith("calendar.") ? "calendar-days" : "calendar-clock",
            "news" => e.StartsWith("memo.") ? "megaphone" : "newspaper",
            _ => e.StartsWith("system.epop") ? "archive" : u.StartsWith("/notes") ? "notebook-pen" : u.StartsWith("/files") || KeptEditOf(n) is not null ? "folder" : "shield-check",
        };
    }

    private static bool ShowAvatar(NotificationItemDto n) =>
        !string.IsNullOrEmpty(n.ActorName) && n.Category is "chat" or "mention" or "mail" or "meeting";

    /// Chat rows are titled "Name · 3 new messages": the list shows the name and a "3 new" chip instead.
    internal static string RowTitle(NotificationItemDto n) =>
        n.EventType == "chat.message" ? StripCount(n.Title) : n.Title;

    private static string StripCount(string title)
    {
        var i = title.LastIndexOf(" · ", StringComparison.Ordinal);
        return i > 0 && title.EndsWith(" new messages", StringComparison.Ordinal) ? title[..i] : title;
    }

    internal static int NewCount(NotificationItemDto n)
    {
        if (n.EventType != "chat.message") return 0;
        var i = n.Title.LastIndexOf(" · ", StringComparison.Ordinal);
        if (i < 0 || !n.Title.EndsWith(" new messages", StringComparison.Ordinal)) return 1;
        return int.TryParse(n.Title[(i + 3)..^" new messages".Length], out var c) ? c : 1;
    }

    /// Where a mention was written, by its link (where Open leads), else by its event: The Hub, Notes, Projects or Chat.
    private static string MentionOrigin(NotificationItemDto n)
    {
        var u = n.TargetUrl ?? "";
        var e = n.EventType.ToLowerInvariant();
        foreach (var (path, head, name) in new[] { ("/hub", "hub.", "The Hub"), ("/notes", "note.", "Notes"), ("/projects", "project.", "Projects"), ("/chat", "chat.", "Chat") })
            if (u.StartsWith(path) || (u.Length == 0 && e.StartsWith(head))) return name;
        return "Chat";
    }

    /// The kind of chat comes with the row (RoomType), not from its text: a deleted group message has none.
    private static string SourceLine(NotificationItemDto n)
    {
        var e = n.EventType.ToLowerInvariant();
        return n.Category switch
        {
            "chat" => e == "chat.emergency" ? "Chat · Emergency" : n.RoomType switch { "group" => "Chat · Group", "dm" => "Chat · Direct message", _ => "Chat" },
            "mention" => $"Mention · {MentionOrigin(n)}",
            "tickets" => TicketNumber(n) is { } num ? $"iDesk · {num}" : "iDesk",
            "meeting" => e == "call.missed" ? "Calls" : e.StartsWith("calendar.") ? "Calendar" : "Meetings",
            "task" => "Tasks",
            "news" => e.StartsWith("memo.") ? "Memo" : "News",
            "mail" => "Mail",
            _ when KeptEditOf(n) is not null => "Files",
            _ => n.TargetUrl?.StartsWith("/notes") == true ? "Notes" : n.TargetUrl?.StartsWith("/hub") == true ? "The Hub" : "iPop",
        };
    }

    private static string? TicketNumber(NotificationItemDto n)
    {
        var last = n.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return last is not null && last.StartsWith('#') ? last : null;
    }

    /// iDesk bodies are "Person · Role · Unit / what happened / #number" (one per line): the person goes in the header, the number in the
    /// source line, so the text shows only what happened.
    private static string[] TicketLines(NotificationItemDto n) =>
        n.Body.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static string BodyText(NotificationItemDto n)
    {
        // Used when the mail itself can't be opened: the subject is the heading, so only the start of the text is left.
        if (HeadingIsBody(n)) return MailParts(n).Start;
        if (n.Category != "tickets") return n.Body;
        var lines = TicketLines(n).Where(l => !l.StartsWith('#')).ToList();
        return lines.Count > 1 ? string.Join("\n", lines.Skip(1)) : n.Body;
    }

    private static string WhoLine(NotificationItemDto n) => n.Category switch
    {
        "chat" => RowTitle(n),
        "tickets" => TicketLines(n) is { Length: > 1 } tl && !tl[0].StartsWith('#') ? tl[0] : "iDesk",
        "system" => "iPop",
        _ => !string.IsNullOrEmpty(n.ActorName) ? PersonName.Display(n.ActorName) : CategoryName(n.Category),
    };

    /// A mail notification is titled with its sender, who already heads the preview: there the subject is the heading.
    private static bool HeadingIsBody(NotificationItemDto n) => n.EventType == "mail.new" && n.ActorName is { } a && n.Body.Length > 0
        && string.Equals(n.Title, IPop.Application.PersonName.Display(a), StringComparison.OrdinalIgnoreCase);

    private string DetailTitle(NotificationItemDto n)
    {
        if (n.EventType == "chat.message")
            return UnreadInChat(n) switch { 0 => "Latest messages", 1 => "New message", var c => $"{c} new messages" };
        return Masked(n.Title, title: true);
    }

    private static string WhenLong(DateTime local)
    {
        if (local.Date == DateTime.Today) return $"Today at {local:HH:mm}";
        if (local.Date == DateTime.Today.AddDays(-1)) return $"Yesterday at {local:HH:mm}";
        return local.ToString("dddd d MMMM 'at' HH:mm");
    }

    private static string MuteLabel(string kind, bool muted) => (muted ? "Unmute " : "Mute ") + CategoryName(kind);

    private IEnumerable<IGrouping<string, NotificationItemDto>> GroupedNotifications =>
        items.GroupBy(n =>
        {
            var local = n.At.Date;
            var today = DateTime.Today;
            if (local == today) return "Today";
            if (local == today.AddDays(-1)) return "Yesterday";
            if (local >= today.AddDays(-7)) return "Earlier this week";
            return "Older";
        });

    // Avatar tile: initials on a colour picked from the name (same name = same colour).
    private static readonly string[] AvatarColors = ["#B45B8C", "#3A86C8", "#6F8290", "#C99A1E", "#A3447F", "#2E9E5B", "#5562B8", "#D9703C"];
    private static string AvatarColor(string? name)
    {
        var h = 0;
        foreach (var ch in name ?? "") h = unchecked(h * 31 + ch);
        return AvatarColors[(h & 0x7fffffff) % AvatarColors.Length];
    }
    private static string Initials(string? name)
    {
        var parts = (name ?? "?").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch { 0 => "?", 1 => parts[0][..1].ToUpperInvariant(), _ => (parts[0][..1] + parts[1][..1]).ToUpperInvariant() };
    }

    internal static string FormatTime(DateTime dt)
    {
        var now = DateTime.Now;
        var diff = now - dt;
        if (diff.TotalMinutes < 1) return "Just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m";
        if (dt.Date == DateTime.Today) return dt.ToString("HH:mm");
        if (dt.Date == DateTime.Today.AddDays(-1)) return "Yesterday";
        if (diff.TotalDays < 7) return dt.ToString("ddd");
        return dt.ToString("dd MMM");
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            try
            {
                module = await JS.InvokeAsync<IJSObjectReference>("import", JsModulePath);
                if (module is not null) await module.InvokeVoidAsync("keys", root);
            }
            catch { /* the list works without it: only Space scrolls and new rows are not held back */ }
        }
        await JS.InvokeVoidAsync("ipop.icons");
        // The menus only exist after the render that opened them; place them now.
        if (snoozeMenuAt is { } at && snoozeMenu is not null)
        {
            snoozeMenuAt = null;
            await PlaceMenuAsync(snoozeMenu, at);
        }
        if (moreMenuAt is { } more && moreMenu is not null)
        {
            moreMenuAt = null;
            await PlaceMenuAsync(moreMenu, more);
        }
    }

    public void Dispose()
    {
        disposed = true;
        Notifs.UnreadChanged -= OnLiveInboxChanged;
        Notifs.InboxSynced -= OnLiveInboxChanged;
        Notifs.PreferencesChanged -= OnLivePreferencesChanged;
        if (mDetail) _ = JS.InvokeVoidAsync("ipop.mobile.clearDetail").AsTask().ContinueWith(_ => { });
        if (module is not null) _ = module.DisposeAsync().AsTask().ContinueWith(_ => { });
        mRef?.Dispose();
        searchCts?.Cancel();
        searchCts?.Dispose();
    }
}
