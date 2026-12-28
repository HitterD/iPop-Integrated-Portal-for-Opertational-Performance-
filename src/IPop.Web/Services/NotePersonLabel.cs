using IPop.Application.Notes;

namespace IPop.Web.Services;

/// The second line of a person in the Notes pickers (share, comment mention): "Department · Site", plus the
/// email when another row in the same list has the same name. Never the NIK or the position (office rule).
public static class NotePersonLabel
{
    public static string Sub(NotePersonDto p, IReadOnlyCollection<NotePersonDto> list)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(p.Department)) parts.Add(p.Department!);
        if (!string.IsNullOrWhiteSpace(p.Site)) parts.Add(p.Site!);
        var twin = list.Any(o => o.Id != p.Id && string.Equals(o.Name, p.Name, StringComparison.OrdinalIgnoreCase));
        if (twin && !string.IsNullOrWhiteSpace(p.Email)) parts.Add(p.Email!);
        return string.Join(" · ", parts);
    }
}
