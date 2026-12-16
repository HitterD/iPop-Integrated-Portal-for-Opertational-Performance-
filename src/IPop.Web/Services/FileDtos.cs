namespace IPop.Web.Services;

public record SynoItemDto(string Name, string Path, bool IsDir, long Size, long Mtime, long Crtime = 0, string? Owner = null);
public record CredentialStatusDto(bool HasCredential, bool IsInvalid, string? Username, string? Server);
public record SiteConnectResultDto(string Server, string Status, string? Error, string? Code = null);
/// <summary>GET /api/files/status row (BIGIS #55 F).</summary>
public record SiteStatusDto(string Server, string State, string? Username, string? Message, DateTime? CheckedAtUtc, string? Cause = null);
/// <summary>Error body of /api/files calls: <c>reason</c> is the cause code (bad_credentials, ip_blocked, …).</summary>
public record FileErrorDto(string? Code, string? Reason, string? Message);
