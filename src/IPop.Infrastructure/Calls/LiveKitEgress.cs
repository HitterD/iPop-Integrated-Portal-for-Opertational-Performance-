using System.Net.Http.Json;
using System.Text.Json;
using IPop.Application.Calls;

namespace IPop.Infrastructure.Calls;

/// LiveKit Egress (Twirp livekit.Egress on the LiveKit server): room-composite MP4 recordings.
public interface ILiveKitEgress
{
    bool IsConfigured { get; }
    Task<string> StartRoomCompositeAsync(string room, string filepath, string templateUrl, CancellationToken ct);
    Task StopAsync(string egressId, CancellationToken ct);
    /// Null only when LiveKit itself says it does not know this egress; any other failure throws.
    Task<LiveKitEgressInfo?> GetAsync(string egressId, CancellationToken ct);
    Task<IReadOnlyList<(string Id, LiveKitEgressInfo Info)>> ListForRoomAsync(string room, CancellationToken ct) =>
        throw new NotSupportedException("Room Egress reconciliation is unavailable.");
    /// Health check for the admin page: true when the Egress API answers at all (any 2xx, or 404).
    Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(IsConfigured);
}

public record LiveKitEgressInfo(string Status, string? Filename, long? Size, long? DurationNs, string? Error, string? Room = null);

public sealed class LiveKitEgress(HttpClient http, ILiveKitTokenService tokens) : ILiveKitEgress
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public bool IsConfigured => tokens.IsConfigured;
    private Uri Base => new(tokens.ServerApiUrl!.Replace("wss://", "https://").Replace("ws://", "http://").TrimEnd('/') + "/twirp/livekit.Egress/");

    private async Task<JsonElement> CallAsync(string method, string? room, object body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Base, method)) { Content = JsonContent.Create(body, options: Json) };
        req.Headers.Authorization = new("Bearer", tokens.GenerateAdminToken(room, record: true));
        using var res = await http.SendAsync(req, ct);
        // Twirp's own "not_found", not the 404 of a proxy or a wrong route.
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound && (await res.Content.ReadAsStringAsync(ct)).Contains("\"not_found\"", StringComparison.Ordinal))
            throw new UnknownEgressException();
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
    }

    public async Task<string> StartRoomCompositeAsync(string room, string filepath, string templateUrl, CancellationToken ct)
    {
        var r = await CallAsync("StartRoomCompositeEgress", room, new
        {
            room_name = room, layout = "speaker", custom_base_url = templateUrl,
            // EncodingOptions.audio_codec supports AAC (LiveKit protocol AudioCodec = 2).
            // preset and advanced are a protobuf oneof: send only advanced.
            advanced = new { width = 1920, height = 1080, framerate = 30, video_bitrate = 4500, audio_codec = "AAC" },
            file_outputs = new[] { new { file_type = "MP4", filepath } },
        }, ct);
        return r.GetProperty("egress_id").GetString()!;
    }

    /// ListEgress for active egresses only (no egress_id: an unknown id answers 404 and would read as "offline").
    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try { await CallAsync("ListEgress", null, new { active = true }, ct); return true; }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return true; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    public async Task StopAsync(string egressId, CancellationToken ct) => await CallAsync("StopEgress", null, new { egress_id = egressId }, ct);

    public async Task<LiveKitEgressInfo?> GetAsync(string egressId, CancellationToken ct)
    {
        JsonElement r;
        // LiveKit lost its data (its Redis keeps nothing on disk): an unknown id answers 404, not an empty list.
        try { r = await CallAsync("ListEgress", null, new { egress_id = egressId }, ct); }
        catch (UnknownEgressException) { return null; }
        if (!r.TryGetProperty("items", out var items) || items.GetArrayLength() == 0) return null;
        return Parse(items[0]);
    }

    public async Task<IReadOnlyList<(string Id, LiveKitEgressInfo Info)>> ListForRoomAsync(string room, CancellationToken ct)
    {
        var r = await CallAsync("ListEgress", room, new { room_name = room }, ct);
        if (!r.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Egress reconciliation returned no authoritative items list.");
        return items.EnumerateArray().Select(e => (e.GetProperty("egress_id").GetString()
            ?? throw new InvalidOperationException("Egress id missing"), Parse(e))).ToList();
    }

    private sealed class UnknownEgressException() : HttpRequestException("LiveKit does not know this egress", null, System.Net.HttpStatusCode.NotFound);

    private static LiveKitEgressInfo Parse(JsonElement e)
    {
        string? file = null; long? size = null; long? dur = null;
        if (e.TryGetProperty("file_results", out var fr) && fr.GetArrayLength() > 0)
        {
            var f = fr[0];
            file = f.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
            size = f.TryGetProperty("size", out var s) ? long.Parse(s.ToString()) : null;
            dur = f.TryGetProperty("duration", out var d) ? long.Parse(d.ToString()) : null;
        }
        var status = e.TryGetProperty("status", out var st) ? st.ToString() : "";
        status = status switch { "0" => "EGRESS_STARTING", "1" => "EGRESS_ACTIVE", "2" => "EGRESS_ENDING", "3" => "EGRESS_COMPLETE", "4" => "EGRESS_FAILED", "5" => "EGRESS_ABORTED", "6" => "EGRESS_LIMIT_REACHED", _ => status };
        return new(status, file, size, dur, e.TryGetProperty("error", out var err) ? err.GetString() : null,
            e.TryGetProperty("room_name", out var room) ? room.GetString() : null);
    }
}
