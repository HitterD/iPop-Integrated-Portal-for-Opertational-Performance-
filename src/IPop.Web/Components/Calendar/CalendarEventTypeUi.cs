using System.Text;

namespace IPop.Web.Components.Calendar;

/// Client mirror of GET /api/calendar/event-types (Admin → Event types, #206). EventCount: admin list only.
public record EventTypeDto(Guid Id, string Slug, string Name, string Icon, string Color, bool CountsAsBusy, bool AutoAllDay,
    bool ShowLabelToColleagues, bool SetChatOnLeave, int SortOrder, bool IsBuiltIn, bool IsEnabled, int? EventCount = null);

/// The event type an entry carries in the feed, a colleague's busy block or a Find a time lane.
public record EventTypeTag(string Slug, string Name, string Icon, string Color, bool CountsAsBusy = true);

/// How event types look and read in Calendar and Admin: the "All day · Busy" hint, the class that colours them and the one
/// style block that defines those classes (colours are an admin's pick, so they come from data, not from a stylesheet).
public static class CalendarEventTypeUi
{
    /// "All day · Busy" | "Busy" | "Free" (mockup "From Admin · Event types").
    public static string Hint(EventTypeDto t) => (t.AutoAllDay ? "All day · " : "") + (t.CountsAsBusy ? "Busy" : "Free");

    /// The colour class: "evt-" + slug (slugs are [a-z0-9-], safe in a class name).
    public static string Css(string slug) => "evt-" + slug;

    /// The swatches Admin offers (Cuti, Sakit, Dinas luar, WFH, then violet, pink, sand, slate).
    public static readonly IReadOnlyList<(string Hex, string Label)> Palette =
    [
        ("#e8590c", "Orange coral"), ("#e0315a", "Raspberry"), ("#0c8599", "Teal"), ("#2f9e44", "Green"),
        ("#6a45d6", "Violet"), ("#b8337f", "Pink"), ("#8e6a22", "Sand"), ("#636366", "Slate"),
    ];

    /// Same list as IPop.Core CalendarEventTypes.Icons (the server checks it too).
    public static readonly IReadOnlyList<string> Icons =
        ["palmtree", "heart-pulse", "briefcase", "home", "plane", "car", "graduation-cap", "coffee", "calendar"];

    public static bool IsColor(string? c) => c is { Length: 7 } && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit);

    /// ".evt-cuti{--a:…;--b:#e8590c;--kind:#e8590c}" for every distinct slug; bad slugs or colours are skipped.
    public static string StyleSheet(IEnumerable<(string Slug, string Color)> types)
    {
        var sb = new StringBuilder();
        foreach (var (slug, color) in types.DistinctBy(t => t.Slug))
        {
            if (!IsColor(color) || slug.Length == 0 || !slug.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) continue;
            sb.Append('.').Append(Css(slug)).Append("{--a:color-mix(in srgb,").Append(color).Append(" 55%,#fff);--b:").Append(color)
              .Append(";--kind:").Append(color).Append('}');
        }
        return sb.ToString();
    }
}
