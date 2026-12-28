namespace IPop.Web.Components.Phone.Notifications;

/// One row of the phone notification list (NF1): one thing (Key), described by its newest notification. Kind = module key
/// for the icon colour (mention/chat/mail/task/meeting/news/system); Group = "Today" / "Earlier …".
public sealed record PhoneNotifRow(string Key, string Kind, string Icon, string Title, string Body, string Time, string Group, bool IsRead, string? Snoozed)
{
    public IReadOnlyList<(string Name, string Color)> Tags { get; init; } = [];
    public string? Need { get; init; }
    public string? NeedIcon { get; init; }
    public int Updates { get; init; } = 1;
    public int New { get; init; }
    public string? Source { get; init; }
    public bool IsDone { get; init; }
}

/// One tag filter chip (the official mail tags).
public sealed record PhoneTagChip(string Name, string Color, int Unread, bool On);

/// One category switch in the phone preferences (NF2). On = notifications allowed.
public sealed record PhoneNotifCategory(string Id, string Label, string Icon, bool On);

/// One snooze choice in the phone sheet.
public sealed record PhoneSnoozeOption(string Label, string Icon, Func<Task>? Run);
