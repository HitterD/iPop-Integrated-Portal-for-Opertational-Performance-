using System.Text.Json.Serialization;
using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// Paged folder listing (audit item 62, F-1): DSM's own offset/limit, sorted by name so every page of one walk
// comes from the same order. A 5,000-entry folder is ten small answers instead of one that holds the page back.
public partial class HttpSynologyGateway : IPagedSynologyGateway
{
    public async Task<SynoListPage> ListFolderPageAsync(string server, string sid, string path, int offset, int limit, CancellationToken ct)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 5000);
        if (path == "/" || string.IsNullOrWhiteSpace(path))
        {
            var shares = await ListSharesAsync(server, sid, ct);
            var all = shares.Select(p => new SynoItem(p.TrimStart('/'), p, true, 0, 0)).ToList();
            return SynoListPage.Slice(all, offset, limit);
        }

        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.List&version=2&method=list&folder_path={Uri.EscapeDataString(path)}"
            + $"&offset={offset}&limit={limit}&sort_by=name&sort_direction=asc&_sid={Uri.EscapeDataString(sid)}&additional={ListAdditional}";
        using var res = await GetShortAsync(url, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new SynoException($"Synology HTTP {(int)res.StatusCode}: {json[..Math.Min(300, json.Length)]}", authFailure: false);
        var probe = System.Text.Json.JsonSerializer.Deserialize<ErrorProbe>(json, _jsonOpts);
        if (probe is not null && !probe.Success)
        {
            var code = probe.Error?.Code;
            if (code == 119) throw new SynoException("Session expired", code, sessionExpired: true);
            throw new SynoException($"Synology error {code}", code);
        }
        var data = System.Text.Json.JsonSerializer.Deserialize<PagedListResp>(json, _jsonOpts)?.Data;
        var files = data?.Files ?? [];
        var items = files.Select(f => new SynoItem(f.Name, f.Path, f.IsDir, f.Additional?.Size ?? 0, f.Additional?.Mtime ?? 0)).ToList();
        // A DSM that leaves "total" out still ends the walk: a short page means nothing is left.
        var total = data?.Total ?? (items.Count < limit ? offset + items.Count : offset + items.Count + 1);
        return new SynoListPage(items, total, offset + items.Count);
    }

    /// <summary>Size and time only. <c>real_path</c> costs DSM an extra lookup per entry and is never shown (audit F-8).</summary>
    internal const string ListAdditional = "[\"size\",\"time\"]";

    private record PagedListResp(bool Success, PagedListData? Data);
    private record PagedListData([property: JsonPropertyName("total")] int? Total, [property: JsonPropertyName("files")] List<FileDto>? Files);
}
