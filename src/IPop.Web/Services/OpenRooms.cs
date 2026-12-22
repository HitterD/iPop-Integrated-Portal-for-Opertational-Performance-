using IPop.Application.Hall;
using IPop.Application.MeetingRooms;

namespace IPop.Web.Services;

/// Which meeting rooms are open: the server's answer (GET /api/meeting-rooms/limits), never the app's own list, because rooms
/// 6–10 are behind a server switch. The first five until it answers, or when an older server does not say.
public static class OpenRooms
{
    public static readonly IReadOnlyList<string> FirstFive = HallBooking.All.Take(5).Select(r => r.Key).ToList();

    public static async Task<IReadOnlyList<string>> LoadAsync(AuthState auth)
    {
        try { return (await auth.GetAsync<BookingLimits>("/api/meeting-rooms/limits"))?.RoomKeys is { Count: > 0 } keys ? keys : FirstFive; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return FirstFive; }
    }
}
