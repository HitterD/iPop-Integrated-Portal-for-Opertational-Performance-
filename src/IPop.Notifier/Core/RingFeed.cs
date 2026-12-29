using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

namespace IPop.Notifier.Core;

/// Meeting rings from /hubs/calls ("meetingRing", "meetingRingEnded") plus GET /api/meeting-rooms/rings on every
/// (re)connect. The hub is joined only when the server answers that route: the server counts /hubs/calls connections
/// to know when a browser left a 1:1 call, so an older server must never see this app there. "client=notifier" tells
/// a newer one not to count it.
public sealed class RingFeed(IPopClient api) : IAsyncDisposable
{
    private readonly SemaphoreSlim one = new(1, 1);
    private readonly long generation = api.Generation;
    private HubConnection? hub;
    private bool stopped;
    private int failures, retrying;
    private bool Current => !stopped && generation == api.Generation && api.IsSignedIn;

    public event Action<MeetingRing>? Ringing;
    public event Action<MeetingRingEnded>? Ended;
    /// The id of the ring on screen, asked before the list is read (one pushed during the read is not judged by it).
    public Func<Guid?>? Showing;
    /// The ring on screen is no longer listed: cancelled, removed or ended while we were away.
    public event Action<Guid>? Gone;
    /// A 1:1 (or group) call rings me or I took one.
    public event Action? CallStarted;

    public async Task RefreshAsync()
    {
        if (!Current) return;
        await one.WaitAsync();
        try
        {
            var showing = Showing?.Invoke();
            if (await ReadAsync() is not { } rings) return;
            if (hub is null)
            {
                if (!await ConnectAsync()) return;
                // What started between the first read and the connection.
                rings = await ReadAsync() ?? rings;
            }
            failures = 0;
            if (showing is { } id && rings.All(r => r.RingId != id)) Gone?.Invoke(id);
            // The newest first: only one card rings.
            foreach (var ring in rings.OrderByDescending(r => r.StartedAt)) Ringing?.Invoke(ring);
        }
        finally { one.Release(); }
    }

    /// null = no answer or a server without meeting rings (then the hub is left too).
    private async Task<List<MeetingRing>?> ReadAsync()
    {
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, "api/meeting-rooms/rings");
            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.MethodNotAllowed)
            {
                await DropAsync();
                return null;
            }
            if (res.IsSuccessStatusCode) return await res.Content.ReadFromJsonAsync<List<MeetingRing>>(IPopClient.Json);
            Log.Warn("ring", "rings not read: " + (int)res.StatusCode);
            RetryLater();
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            Log.Warn("ring", "rings not read: " + ex.GetType().Name);
            RetryLater();
            return null;
        }
    }

    private async Task<bool> ConnectAsync()
    {
        var next = new HubConnectionBuilder()
            .WithUrl(new Uri(api.Server, "hubs/calls?client=notifier"), o => o.AccessTokenProvider = () => api.AccessTokenAsync())
            .WithAutomaticReconnect(new Feed.ForeverRetry())
            .Build();
        next.On<MeetingRing>("meetingRing", r => Ringing?.Invoke(r));
        next.On<MeetingRingEnded>("meetingRingEnded", e => Ended?.Invoke(e));
        next.On<JsonElement>("callStateChanged", room => { if (api.UserId is { } me && MeetingRing.IsMyCall(room, me)) CallStarted?.Invoke(); });
        // Also sent to this user's connections; nothing to do with them here ("Answered" is for the inviter's web tab).
        next.On<JsonElement>("meetingRingAnswered", _ => { });
        // For the web tab on this PC ("sounding" reports come back to all of the person's connections).
        next.On<JsonElement>("meetingRingSounding", _ => { });
        next.On<JsonElement>("webrtcSignalReceived", _ => { });
        next.On("callEnded", () => { });
        next.Reconnected += _ => RefreshAsync();
        next.Closed += async _ =>
        {
            if (!ReferenceEquals(hub, next)) return;
            hub = null;
            await Task.Delay(ReconnectDelay.Spread(30, Random.Shared));
            await RefreshAsync();
        };
        try
        {
            await next.StartAsync();
            if (!Current) { await next.DisposeAsync(); return false; }
            hub = next;
            Log.Info("ring", "connected");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("ring", "not connected: " + ex.GetType().Name);
            await next.DisposeAsync();
            RetryLater();
            return false;
        }
    }

    /// Without the hub nothing else tries again before the notification hub reconnects, so this does: 2, 7, 12 … 30 s.
    /// With the hub on, its own reconnect reads the rings again.
    private void RetryLater()
    {
        if (!Current || hub is not null || Interlocked.Exchange(ref retrying, 1) == 1) return;
        var wait = ReconnectDelay.Retry(failures++, Random.Shared);
        _ = Task.Run(async () =>
        {
            await Task.Delay(wait);
            Interlocked.Exchange(ref retrying, 0);
            if (hub is null) await RefreshAsync();
        });
    }

    private async Task DropAsync()
    {
        var old = hub;
        hub = null;
        if (old is not null) try { await old.DisposeAsync(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        stopped = true;
        await DropAsync();
    }
}
