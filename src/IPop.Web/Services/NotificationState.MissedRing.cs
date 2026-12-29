using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.MeetingRooms;

namespace IPop.Web.Services;

/// The banner of a missed ring stays until the person closes it, so it has to go by itself when its Join leads nowhere: the
/// meeting was cancelled or ended, they were taken off it, or they are in it already.
public partial class NotificationState
{
    private static readonly TimeSpan MissedRingAgain = TimeSpan.FromMinutes(1);
    /// Longest wait in one go: a PC that slept or has a wrong clock still finds out.
    private static readonly TimeSpan MissedRingLongest = TimeSpan.FromMinutes(30);

    /// The person opened or joined this meeting (here or on another device), or answered its ring late.
    public void CloseMissedRing(Guid meetingId)
    {
        foreach (var b in _activeBanners.Where(b => b.JoinMeeting == meetingId).ToList()) DismissBanner(b.Id);
    }

    /// Something about this meeting changed (Empty: no meeting named, or the connection was away): ask again for its banner.
    internal void RecheckMissedRings(Guid meetingId)
    {
        foreach (var b in _activeBanners.Where(b => b.JoinMeeting is { } m && (meetingId == Guid.Empty || m == meetingId)).ToList()) WatchMissedRing(b);
    }

    /// Asks now, and again when the meeting should be over: nothing tells a tab that a meeting simply ended.
    private void WatchMissedRing(ShellNotificationBanner banner)
    {
        banner.Watch?.Cancel();
        if (banner.Cts.IsCancellationRequested) return;
        banner.Watch = CancellationTokenSource.CreateLinkedTokenSource(banner.Cts.Token);
        _ = WatchMissedRingAsync(banner.Id, banner.JoinMeeting!.Value, banner.Watch.Token);
    }

    private async Task WatchMissedRingAsync(Guid banner, Guid meeting, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                var (over, endAt) = await MissedRingOverAsync(meeting, stop);
                stop.ThrowIfCancellationRequested();
                if (over) { DismissBanner(banner); return; }
                var left = endAt is { } end ? end - _time.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(2) : MissedRingAgain;
                // Past its end while people are still inside, or no answer: every minute.
                await Task.Delay(left <= TimeSpan.Zero ? MissedRingAgain : left < MissedRingLongest ? left : MissedRingLongest, _time, stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// Over = Join would not let them in. A server that does not answer says nothing: the banner stays.
    private async Task<(bool Over, DateTime? EndAt)> MissedRingOverAsync(Guid meeting, CancellationToken stop)
    {
        try
        {
            using var res = await _auth.SendAsync(HttpMethod.Post, $"/api/meeting-rooms/meetings/{meeting}/open");
            if (res.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden) return (true, null);
            if (!res.IsSuccessStatusCode) return (false, null);
            var link = await res.Content.ReadFromJsonAsync<MeetingLinkDto>(stop);
            return link is null ? (false, null) : (link.State != MeetingLinkState.Ready, link.EndAt.ToUniversalTime());
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or NotSupportedException || (e is TaskCanceledException && !stop.IsCancellationRequested)) { return (false, null); }
    }
}
