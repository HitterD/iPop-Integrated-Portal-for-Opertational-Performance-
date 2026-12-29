using IPop.Web.Components.Meetings;
using IPop.Web.Pages;

namespace IPop.Web.Components.Notifications;

/// Join on a meeting invitation: there before and after the person answers it.
public partial class NotificationQuickAction : IDisposable
{
    private sealed record JoinButton(string Href, string Label, string Icon, bool Open);

    private readonly CancellationTokenSource disposed = new();
    private bool watching;

    /// The one place that says where Join goes: today the meeting's existing room or call link, by the same rule as the
    /// meeting's own page in Calls &amp; Meetings, and open from the same time. A per-meeting join link replaces Href here.
    private JoinButton? Join
    {
        get
        {
            if (meeting is not { Status: "aktif" } m || Utc(m.EndAt) <= DateTime.UtcNow) return null;
            var view = MeetingDetailModel.FromMeeting(m, Auth.Me?.UserId);
            if (view.JoinHref is not { } href || view.MyResponse is not ("pending" or "accept" or "maybe")) return null;
            var open = CallsSchedule.CanJoin(Utc(m.StartAt), Utc(m.EndAt), DateTime.UtcNow);
            var label = !open ? view.JoinOpensText : view.Kind == MeetingKinds.Room ? "Join meeting" : "Join call";
            return new(href, label, MeetingKinds.Icon(view.Kind), open);
        }
    }

    /// The button opens, and later goes away, while the preview stays on screen.
    private async Task WatchJoinWindowAsync(DateTime startUtc, DateTime endUtc)
    {
        watching = true;
        var stop = disposed.Token;
        try
        {
            foreach (var at in new[] { startUtc - CallsSchedule.JoinLead, endUtc })
            {
                // An hour at a time: Task.Delay has an upper limit and a meeting can be months away.
                for (var wait = at - DateTime.UtcNow; wait > TimeSpan.Zero; wait = at - DateTime.UtcNow)
                    await Task.Delay(TimeSpan.FromTicks(Math.Min(wait.Ticks, TimeSpan.TicksPerHour)), stop);
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose() => disposed.Cancel();
}
