using IPop.Web.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace IPop.Web.Components.Search;

/// The search's person avatar: the same rounded square (.pav, components/avatars.css) as PersonAvatar, built from what a People
/// payload carries (photo id, server colour, initials). Plain markup, not a component: a People list renders 20+ of them on
/// every arrow key, and the photo viewer PersonAvatar brings is not needed here.
public static class SearchAvatar
{
    public static RenderFragment Render(string? initials, string? color, string? photoId, int size, string? status = null) => b =>
    {
        var bg = string.IsNullOrEmpty(color) ? "var(--accent)" : color;
        var style = AvatarPhotos.ById(photoId) is { } url ? $"background:{bg} url('{url}') center/cover no-repeat;color:transparent" : $"background:{bg}";
        var font = Math.Max(8, (int)Math.Round(size * 0.36));
        var dot = Math.Clamp((int)Math.Round(size * 0.26), 8, 18);
        b.OpenElement(0, "span");
        b.AddAttribute(1, "class", "pav");
        b.AddAttribute(2, "style", $"{style};width:{size}px;height:{size}px;border-radius:{PersonAvatar.Radius(size)}px;font-size:{font}px;--pav-dot:{dot}px;flex:none");
        b.AddAttribute(3, "aria-hidden", "true");
        b.OpenElement(4, "span");
        b.AddAttribute(5, "class", "pav-in");
        b.AddContent(6, initials);
        b.CloseElement();
        if (!string.IsNullOrEmpty(status))
        {
            b.OpenElement(7, "span");
            b.AddAttribute(8, "class", $"pav-dot {status}");
            b.CloseElement();
        }
        b.CloseElement();
    };
}
