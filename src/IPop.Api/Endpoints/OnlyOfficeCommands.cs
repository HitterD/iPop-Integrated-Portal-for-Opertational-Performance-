using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPop.Api.Endpoints;

/// <summary>
/// The Document Server's command service, for the edited documents it keeps after a refused save ("forgotten" files).
/// Every method throws <see cref="HttpRequestException"/> when the Document Server gives no usable answer.
/// </summary>
public sealed class OnlyOfficeCommands(HttpClient http, IConfiguration cfg)
{
    // c_oAscServerCommandErrors of the Document Server
    private const int NoError = 0, NoSuchDocument = 1, NoCallback = 2;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private string ServerUrl => cfg["OnlyOffice:ServerUrl"] ?? "http://localhost:8088";

    /// <summary>Where to fetch the kept copy, or null when there is none.</summary>
    public async Task<Uri?> FindCopyAsync(string key, CancellationToken ct)
    {
        var answer = await SendAsync("getForgotten", key, ct, NoSuchDocument);
        if (answer.GetProperty("error").GetInt32() == NoSuchDocument) return null;
        return (answer.TryGetProperty("url", out var url) ? OnlyOfficeEndpoints.ResolveEditedFileUrl(ServerUrl, url.GetString() ?? "") : null)
            ?? throw new HttpRequestException("The Document Server named no usable address for the copy.");
    }

    public Task DeleteCopyAsync(string key, CancellationToken ct) => SendAsync("deleteForgotten", key, ct, NoSuchDocument);

    /// <summary>Is someone in the document right now?</summary>
    public async Task<bool> IsOpenAsync(string key, CancellationToken ct)
    {
        var answer = await SendAsync("info", key, ct, NoSuchDocument, NoCallback);
        return answer.TryGetProperty("users", out var users) && users.ValueKind == JsonValueKind.Array && users.GetArrayLength() > 0;
    }

    /// <summary>Opens the copy for reading. The caller disposes the response.</summary>
    public async Task<HttpResponseMessage> OpenCopyAsync(Uri url, CancellationToken ct)
    {
        try
        {
            var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (res.IsSuccessStatusCode) return res;
            res.Dispose();
            throw new HttpRequestException($"The Document Server answered {(int)res.StatusCode} for the copy.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HttpRequestException("The Document Server did not answer in time."); }
    }

    private async Task<JsonElement> SendAsync(string command, string key, CancellationToken ct, params int[] accepted)
    {
        var secret = OnlyOfficeEndpoints.JwtSecret(cfg) ?? throw new HttpRequestException("OnlyOffice:JwtSecret is not set.");
        var token = OnlyOfficeJwt.Sign(new JsonObject { ["c"] = command, ["key"] = key }, secret, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CommandTimeout);
        try
        {
            using var res = await http.PostAsJsonAsync(new Uri(new Uri(ServerUrl), "/command"), new { token }, limit.Token);
            res.EnsureSuccessStatusCode();
            var answer = await res.Content.ReadFromJsonAsync<JsonElement>(limit.Token);
            if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("error", out var e) || !e.TryGetInt32(out var error)
                || (error != NoError && !accepted.Contains(error)))
                throw new HttpRequestException($"The Document Server refused \"{command}\".");
            return answer;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"The Document Server gave no usable answer to \"{command}\".", ex);
        }
    }
}
