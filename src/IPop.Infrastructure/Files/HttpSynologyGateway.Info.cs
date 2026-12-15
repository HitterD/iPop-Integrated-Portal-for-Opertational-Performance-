using System.Text.Json;
using System.Text.Json.Serialization;
using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// File info and write-permission checks for the ONLYOFFICE editor (audit item 62, B-3/B-7).
public partial class HttpSynologyGateway
{
    /// DSM answers a missing file inside a successful getinfo with a per-file code (408 = no such file).
    private const int NoSuchFile = 408;
    /// Parameter errors: this DSM did not understand the request, so the answer is "unknown", not "no".
    private static readonly HashSet<int> UnansweredCodes = [101, 102, 103, 104, 114, 120];

    public async Task<SynoFileInfo> GetFileInfoAsync(string server, string sid, string path, CancellationToken ct)
    {
        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.List&version=2&method=getinfo"
            + $"&path={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { path }))}"
            + $"&additional=[\"size\",\"time\",\"perm\"]&_sid={Uri.EscapeDataString(sid)}";
        using var res = await GetShortAsync(url, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new SynoException($"Synology HTTP {(int)res.StatusCode}", authFailure: false);
        ThrowOnError(json);
        var file = JsonSerializer.Deserialize<InfoResp>(json, _jsonOpts)?.Data?.Files?.FirstOrDefault();
        if (file is null || file.Code is not null)
            throw new SynoException("File not found", file?.Code ?? NoSuchFile);
        var add = file.Additional;
        return new SynoFileInfo(file.Path ?? path, add?.Size ?? 0, add?.Time?.Mtime ?? 0, add?.Perm?.Acl?.Write);
    }

    public async Task<bool?> CanWriteAsync(string server, string sid, string dir, string filename, CancellationToken ct)
    {
        // DSM's own upload dialog sends these as JSON strings; overwrite=true asks "may I replace it".
        var url = $"{BaseFor(server)}/webapi/entry.cgi?api=SYNO.FileStation.CheckPermission&version=3&method=write"
            + $"&path={Uri.EscapeDataString(JsonSerializer.Serialize(dir))}"
            + $"&filename={Uri.EscapeDataString(JsonSerializer.Serialize(filename))}"
            + $"&overwrite=true&create_only=false&_sid={Uri.EscapeDataString(sid)}";
        using var res = await GetShortAsync(url, ct);
        var json = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new SynoException($"Synology HTTP {(int)res.StatusCode}", authFailure: false);
        var probe = JsonSerializer.Deserialize<ErrorProbe>(json, _jsonOpts);
        if (probe is null) return null;
        if (probe.Success) return true;
        var code = probe.Error?.Code;
        if (code == 119) throw new SynoException("Session expired", code, sessionExpired: true);
        return code is int c && UnansweredCodes.Contains(c) ? null : false;
    }

    private static void ThrowOnError(string json)
    {
        var probe = JsonSerializer.Deserialize<ErrorProbe>(json, _jsonOpts);
        if (probe is null || probe.Success) return;
        var code = probe.Error?.Code;
        if (code == 119) throw new SynoException("Session expired", code, sessionExpired: true);
        throw new SynoException($"Synology error {code}", code);
    }

    private record InfoResp(bool Success, InfoData? Data);
    private record InfoData([property: JsonPropertyName("files")] List<InfoFile>? Files);
    private record InfoFile(string? Path, [property: JsonPropertyName("code")] int? Code, InfoAdditional? Additional);
    private record InfoAdditional(long Size, TimeDto? Time, PermDto? Perm);
    private record PermDto([property: JsonPropertyName("acl")] AclDto? Acl);
    private record AclDto([property: JsonPropertyName("write")] bool? Write);
}
