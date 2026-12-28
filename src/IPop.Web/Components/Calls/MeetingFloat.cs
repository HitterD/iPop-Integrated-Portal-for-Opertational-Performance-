using IPop.Web.Services;

namespace IPop.Web.Components.Calls;

/// Who the minimized meeting window shows (mockup 04 A1): a screen someone else shares, else the person
/// speaking now, else the last one who spoke, else someone with a camera, else anyone else, else you.
/// Your own voice never takes the window (you know you are talking). The current pick sticks while it
/// still speaks, so two people talking over each other do not flip the window back and forth.
public static class MeetingFloat
{
    public sealed record Target(MeetingRoomState.Person Person, bool Screen)
    {
        /// What meeting-rooms.js attaches: "screen", "camera" or null (no video: the window shows initials).
        public string? Source => Screen ? "screen" : Person.CamOn ? "camera" : null;
    }

    public static Target? Pick(IReadOnlyList<MeetingRoomState.Person> people, string? last)
    {
        if (people.Count == 0) return null;
        var others = people.Where(p => !p.IsLocal).ToList();
        if (others.FirstOrDefault(p => p.Sharing) is { } sharer) return new(sharer, true);
        var current = others.FirstOrDefault(p => p.Identity == last);
        if (current is { Speaking: true }) return new(current, false);
        if (others.FirstOrDefault(p => p.Speaking) is { } speaking) return new(speaking, false);
        if (current is not null) return new(current, false);
        var pick = others.FirstOrDefault(p => p.CamOn) ?? others.FirstOrDefault() ?? people.FirstOrDefault(p => p.IsLocal) ?? people[0];
        return new(pick, false);
    }

    /// "Rina Wulandari" -> "Rina W."; one word stays as it is.
    public static string ShortName(MeetingRoomState.Person p)
    {
        if (p.IsLocal) return "You";
        var parts = (string.IsNullOrWhiteSpace(p.Name) ? p.Identity : p.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? parts.FirstOrDefault() ?? "" : $"{parts[0]} {char.ToUpperInvariant(parts[^1][0])}.";
    }

    public static string Initials(MeetingRoomState.Person p) =>
        string.Concat((string.IsNullOrWhiteSpace(p.Name) ? p.Identity : p.Name)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(2).Select(s => char.ToUpperInvariant(s[0])));
}
