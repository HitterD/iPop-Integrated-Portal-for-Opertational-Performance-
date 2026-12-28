using IPop.Web.Models;

namespace IPop.Web.Pages;

public partial class Chat
{
    /// "Last seen 5m ago" goes stale on its own: one render a minute, only while such a label shows. (It used to be kept
    /// fresh by the renders for everybody's presence events.)
    private readonly PeriodicTimer lastSeenTimer = new(TimeSpan.FromMinutes(1));

    private async Task KeepLastSeenFreshAsync()
    {
        while (await lastSeenTimer.WaitForNextTickAsync())
            if (LastSeen.OnScreen(ChatSvc.ActiveRoom, Auth.Me?.UserId, drawerOpen)) await InvokeAsync(StateHasChanged);
    }
}
