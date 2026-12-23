using IPop.Web.Components.Notifications;

namespace IPop.Web.Pages;

/// Which light action the preview offers (Components/Notifications/NotificationQuickAction does the rest).
public partial class Notifications
{
    private static QuickTarget? QuickOf(NotificationItemDto n) => QuickTarget.Of(n.EventType, n.TargetUrl, n.Needs, n.Category);
}
