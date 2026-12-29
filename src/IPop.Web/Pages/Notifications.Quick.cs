using IPop.Application.Notifications;
using IPop.Web.Components.Notifications;

namespace IPop.Web.Pages;

/// Which light action the preview offers (Components/Notifications/NotificationQuickAction does the rest).
public partial class Notifications
{
    /// The row the person opened themselves (click, J/K, a tap); rows the page selects on its own do not count.
    private string? chosenKey;

    private static QuickTarget? QuickOf(NotificationItemDto n) => QuickTarget.Of(n.EventType, n.TargetUrl, n.Needs, n.Category);

    /// Edits that were not saved: Files draws the whole preview, from what the server says now.
    private static Guid? KeptEditOf(NotificationItemDto n) => KeptEditNotice.Is(n.EventType) ? KeptEditNotice.IdOf(n.TargetUrl) : null;

    /// A row with a page of its own to go to. A missed call has Call back; unsaved edits lead to this very preview.
    private static bool CanOpen(NotificationItemDto n) => n.EventType != "call.missed" && KeptEditOf(n) is null && TargetOf(n) is not null;
}
