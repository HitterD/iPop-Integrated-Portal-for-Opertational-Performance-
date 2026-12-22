using IPop.Application;
using IPop.Web.Models;
using Microsoft.AspNetCore.Components;

namespace IPop.Web.Components.DirectoryUi;

/// What the desktop Directory rows, cards, quick strip and profile panel show the same way.
public static class Dx
{
    /// Title Case for display only (the HR data keeps its capitals).
    public static string Name(Employee p) => PersonName.Display(p.Name);

    /// The first two words, for the quick strip.
    public static string ShortName(Employee p) =>
        string.Join(' ', Name(p).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));

    /// Only Online / Busy / Away / On leave get a label; offline is just the grey dot.
    public static bool HasStatusLabel(Employee p) => p.Status is "on" or "busy" or "away" or "leave";

    /// "Department › Section", empty when neither is known.
    public static string Unit(Employee p) => p.Department == "—" ? "" : p.Placement;

    public static string Site(Employee p) => p.Site == "—" ? "" : p.Site;

    /// A text with what the search matched in <mark>.
    public static RenderFragment Mark(string text, string? query, bool fuzzy = false) => builder =>
    {
        if (string.IsNullOrEmpty(query)) { builder.AddContent(4, text); return; } // most rows, while scrolling
        var at = 0;
        foreach (var (start, length) in DirectoryMatch.Spans(text, query, fuzzy))
        {
            builder.AddContent(0, text[at..start]);
            builder.OpenElement(1, "mark");
            builder.AddAttribute(2, "class", "dir-hl");
            builder.AddContent(3, text.Substring(start, length));
            builder.CloseElement();
            at = start + length;
        }
        builder.AddContent(4, text[at..]);
    };
}
