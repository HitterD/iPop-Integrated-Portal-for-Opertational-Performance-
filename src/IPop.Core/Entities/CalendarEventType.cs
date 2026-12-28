namespace IPop.Core.Entities;

/// A calendar event type an admin defines (Admin → Event types, #206): Cuti, Sakit, Dinas luar, WFH and custom ones.
/// A personal event picks one through <see cref="CalendarEvent.CustomTypeId"/>; the type decides how the event counts for
/// other people (Busy or Free), whether it starts as All day, whether colleagues see its name instead of a grey "Busy",
/// and whether it puts Chat on "On leave".
public class CalendarEventType
{
    public Guid Id { get; set; }
    /// Lower-case key, unique, [a-z0-9-] (used as a CSS class on the calendar), e.g. "cuti", "dinas-luar".
    public required string Slug { get; set; }
    public required string Name { get; set; }
    /// A Lucide icon from <see cref="CalendarEventTypes.Icons"/>.
    public required string Icon { get; set; }
    /// "#rrggbb".
    public required string Color { get; set; }
    /// Busy in Find a time and for colleagues; false = Free for everyone else (still on the owner's calendar).
    public bool CountsAsBusy { get; set; } = true;
    /// New events of this type start (and stay) All day.
    public bool AutoAllDay { get; set; }
    /// Colleagues who only see Busy see the type's name and colour instead (never for a Private event).
    public bool ShowLabelToColleagues { get; set; }
    /// Being on an event of this type today makes Chat show "On leave · back …".
    public bool SetChatOnLeave { get; set; }
    public int SortOrder { get; set; }
    /// The four seeded types: they can be changed and disabled but never removed.
    public bool IsBuiltIn { get; set; }
    /// Disabled types leave New event; events already made keep their type.
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}

/// Rules shared by the admin endpoints, the seed and the UI.
public static class CalendarEventTypes
{
    /// The icons an admin may pick: the nine Lucide icons already used in iPop (mockup "Admin → Event types").
    public static readonly IReadOnlyList<string> Icons =
        ["palmtree", "heart-pulse", "briefcase", "home", "plane", "car", "graduation-cap", "coffee", "calendar"];

    public const string Cuti = "cuti", Sakit = "sakit", DinasLuar = "dinas-luar", Wfh = "wfh";

    /// Deterministic ids of the built-ins, so the HasData seed is the same on every database and every run.
    public static readonly Guid CutiId = new("6c0f5a7e-2d1b-4c8e-9a11-0000000000a1");
    public static readonly Guid SakitId = new("6c0f5a7e-2d1b-4c8e-9a11-0000000000a2");
    public static readonly Guid DinasLuarId = new("6c0f5a7e-2d1b-4c8e-9a11-0000000000a3");
    public static readonly Guid WfhId = new("6c0f5a7e-2d1b-4c8e-9a11-0000000000a4");

    private static readonly DateTime SeededAt = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);

    /// The four built-ins (owner-approved: Cuti orange-coral palm, auto all-day, label to colleagues, Chat On leave;
    /// Sakit and Dinas luar Busy only; WFH Free).
    public static CalendarEventType[] BuiltIns() =>
    [
        new() { Id = CutiId, Slug = Cuti, Name = "Cuti", Icon = "palmtree", Color = "#e8590c", CountsAsBusy = true, AutoAllDay = true,
            ShowLabelToColleagues = true, SetChatOnLeave = true, SortOrder = 1, IsBuiltIn = true, IsEnabled = true, CreatedAt = SeededAt },
        new() { Id = SakitId, Slug = Sakit, Name = "Sakit", Icon = "heart-pulse", Color = "#e0315a", CountsAsBusy = true, AutoAllDay = false,
            ShowLabelToColleagues = false, SetChatOnLeave = false, SortOrder = 2, IsBuiltIn = true, IsEnabled = true, CreatedAt = SeededAt },
        new() { Id = DinasLuarId, Slug = DinasLuar, Name = "Dinas luar", Icon = "briefcase", Color = "#0c8599", CountsAsBusy = true, AutoAllDay = false,
            ShowLabelToColleagues = false, SetChatOnLeave = false, SortOrder = 3, IsBuiltIn = true, IsEnabled = true, CreatedAt = SeededAt },
        new() { Id = WfhId, Slug = Wfh, Name = "WFH", Icon = "home", Color = "#2f9e44", CountsAsBusy = false, AutoAllDay = false,
            ShowLabelToColleagues = false, SetChatOnLeave = false, SortOrder = 4, IsBuiltIn = true, IsEnabled = true, CreatedAt = SeededAt },
    ];

    public static bool IsIcon(string? icon) => icon is not null && Icons.Contains(icon);

    /// "#rrggbb" only (lower or upper hex).
    public static bool IsColor(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit);

    /// A slug from a name: lower-case letters and digits, other runs become one "-", at most 32 characters.
    public static string SlugOf(string name)
    {
        var chars = new List<char>();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') chars.Add(c);
            else if (chars.Count > 0 && chars[^1] != '-') chars.Add('-');
        }
        var slug = new string(chars.ToArray()).Trim('-');
        if (slug.Length > 32) slug = slug[..32].TrimEnd('-');
        return slug.Length == 0 ? "type" : slug;
    }

    public static bool IsSlug(string? slug) =>
        slug is { Length: > 0 and <= 32 } && slug.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') && slug[0] != '-' && slug[^1] != '-';
}
