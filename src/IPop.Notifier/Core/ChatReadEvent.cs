using System.Text.Json;

namespace IPop.Notifier.Core;

/// SignalR event "chatRead" on /hubs/notification (BIGIS #162): the person read a chat room somewhere else (web, phone,
/// this app), so its popup / toast here can go. Payload: <c>{ "roomId": "&lt;guid&gt;" }</c>. A bare guid string or an
/// array of them is accepted too, so a small server change never silently breaks the dismissal. Pure, no Windows parts
/// (compiled into IPop.Tests).
public static class ChatReadEvent
{
    public const string Name = "chatRead";

    /// The room ids named by the payload, lower-case "D" format; empty for anything it can't read (never throws).
    public static IReadOnlyList<string> RoomsOf(JsonElement e)
    {
        var rooms = new List<string>();
        try { Collect(e, rooms, 0); } catch { rooms.Clear(); }
        return rooms;
    }

    private static void Collect(JsonElement e, List<string> rooms, int depth)
    {
        if (depth > 2) return;
        switch (e.ValueKind)
        {
            case JsonValueKind.String when Guid.TryParse(e.GetString(), out var g):
                rooms.Add(g.ToString());
                break;
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray()) Collect(x, rooms, depth + 1);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                    if (p.Name.Equals("roomId", StringComparison.OrdinalIgnoreCase)) Collect(p.Value, rooms, depth + 1);
                break;
        }
    }
}
