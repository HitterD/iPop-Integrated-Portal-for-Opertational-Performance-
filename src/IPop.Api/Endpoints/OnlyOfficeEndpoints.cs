using System.Security.Cryptography;
using IPop.Infrastructure.Chat;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using IPop.Api.Rbac;
using IPop.Application.Files;
using IPop.Application.Realtime;
using IPop.Infrastructure.Files;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Api.Endpoints;

public static class OnlyOfficeEndpoints
{
    public static IEndpointRouteBuilder MapOnlyOffice(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/onlyoffice");

        // 1. Editor config for the signed-in browser. mode=view opens read-only ("Open full view");
        //    otherwise the editor opens in edit mode only when the user's NAS account may write the file.
        g.MapGet("/config", async (string server, string path, string? mode, HttpContext http, IConfiguration cfg, IPopDbContext db,
            IFileAccessService fileSvc, IMemoryCache cache, KeptEdits kept, CancellationToken ct) =>
        {
            var nik = http.User.FindFirst("nik")?.Value;
            if (string.IsNullOrWhiteSpace(nik)) return Results.Unauthorized();
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Nik == nik, ct);
            if (user is null) return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(path))
                return Results.BadRequest(new { code = "server_and_path_required" });
            if (mode is not (null or "" or "edit" or "view"))
                return Results.BadRequest(new { code = "invalid_mode", message = "mode must be edit or view." });

            var jwtSecret = JwtSecret(cfg);
            if (jwtSecret is null)
                return Results.Json(new { code = "onlyoffice_not_configured", message = "The document editor is not set up yet. Please contact IT." }, statusCode: 503);

            // Validasi kredensial Synology user sebelum membuka editor kolaborasi
            var cred = await fileSvc.GetCredentialAsync(user.Id, server.Trim().ToLowerInvariant(), ct);
            if (!cred.Found || cred.Credential is null || !cred.Credential.HasCredential || cred.Credential.IsInvalid)
                return CredentialRequired(server);

            var ext = Path.GetExtension(path).ToLowerInvariant();
            var docType = GetDocumentType(ext);
            if (docType is null)
                return Results.BadRequest(new { code = "unsupported_office_format", message = "Document format is not supported by ONLYOFFICE." });

            var cleanPath = path.Trim();
            var account = HomeAccount(cleanPath, cred.Credential.Username);
            if (account is not null) fileSvc.ExpectAccount(user.Id, server, account);
            SynoFileInfo info;
            bool canWrite;
            try
            {
                info = await fileSvc.GetFileInfoAsync(user.Id, server, cleanPath, ct);
                canWrite = mode != "view" && await fileSvc.CanWriteAsync(user.Id, server, cleanPath, info, ct);
            }
            catch (SynoException ex) when (ex.IsAuthFailure) { return CredentialRequired(server); }
            catch (SynoException ex) when (ex.Code == 408) { return Results.NotFound(new { code = "file_not_found", message = "This file no longer exists on the NAS." }); }
            catch (SynoException ex) { return Results.Json(new { code = "synology_error", message = ex.Message }, statusCode: 502); }

            var internalApiUrl = cfg["OnlyOffice:InternalApiUrl"] ?? "http://host.docker.internal:5083";
            var exp = DateTimeOffset.UtcNow.Add(FileLinkLifetime).ToUnixTimeSeconds();
            var token = CreateFileToken(LinkKey(cfg), user.Id, server, cleanPath, exp, account);
            var query = $"server={Uri.EscapeDataString(server)}&path={Uri.EscapeDataString(cleanPath)}&userId={user.Id}&exp={exp}&token={token}"
                + (account is null ? "" : $"&account={Uri.EscapeDataString(account)}");
            var key = OnlyOfficeDocKey.Resolve(cache,
                OnlyOfficeDocKey.Compute(OnlyOfficeDocKey.Secret(cfg), server, cleanPath, info.Mtime, info.Size, canWrite, account));
            var hasUnsavedEdits = canWrite && await kept.OpenedAsync(key, ct);

            var config = BuildConfig(docType, ext, cleanPath, key, canWrite,
                downloadUrl: $"{internalApiUrl}/api/onlyoffice/file?{query}",
                callbackUrl: $"{internalApiUrl}/api/onlyoffice/callback?{query}",
                userId: user.Id.ToString(), userName: string.IsNullOrWhiteSpace(user.Name) ? user.Nik : user.Name);
            config["token"] = OnlyOfficeJwt.Sign(config, jwtSecret, DateTimeOffset.UtcNow, ConfigTokenLifetime);
            config["serverUrl"] = PublicServerUrl(cfg, http);   // not signed: only the browser uses it
            if (hasUnsavedEdits) config["hasUnsavedEdits"] = true;   // same
            return Results.Text(config.ToJsonString(), "application/json");
        }).RequireAuthorization().RequirePermission("files.read");

        // 2. Endpoint file: Diunduh oleh ONLYOFFICE server (tanpa cookie, validasi token)
        g.MapGet("/file", async (string server, string path, Guid userId, long? exp, string token, string? account, IConfiguration cfg, IFileAccessService svc, CancellationToken ct) =>
        {
            if (!ValidateFileToken(LinkKey(cfg), userId, server, path, exp, token, account))
                return Results.Unauthorized();
            if (account is not null) svc.ExpectAccount(userId, server, account);

            try
            {
                var stream = await svc.DownloadAsync(userId, server, path.Trim(), ct);
                var filename = Path.GetFileName(path);
                var ext = Path.GetExtension(path).ToLowerInvariant();
                var mime = GetMimeType(ext);
                return Results.File(stream, mime, filename);
            }
            catch (SynoException ex) when (ex.IsAuthFailure) { return Results.Json(new { code = "synology_credential_required", message = ex.Message }, statusCode: 401); }
            catch (SynoException ex) { return Results.Json(new { code = "synology_error", message = ex.Message }, statusCode: 502); }
        });

        // 3. Save callback from the Document Server. Only accepted with the docserver's JWT (B-2); the file is
        //    written with the credential of a session member the NAS lets write it, never blindly the opener (B-3).
        g.MapPost("/callback", async (string server, string path, Guid userId, long? exp, string token, string? account, HttpContext http, IConfiguration cfg,
            IFileAccessService svc, HttpClient httpClient, IPopDbContext db, IMemoryCache cache, IRealtime realtime, IServiceScopeFactory scopes, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("OnlyOfficeEndpoints");
            if (!ValidateFileToken(LinkKey(cfg), userId, server, path, exp, token, account))
                return Results.Unauthorized();
            var jwtSecret = JwtSecret(cfg);
            if (jwtSecret is null) return Results.Json(new { error = 1 }, statusCode: 503);

            JsonElement body;
            try { body = await http.Request.ReadFromJsonAsync<JsonElement>(cancellationToken: ct); }
            catch (Exception ex)
            {
                logger.LogWarning("OnlyOffice callback parse failed: {Error}", ex.Message);
                return Results.Json(new { error = 1 });
            }
            var bodyToken = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var signed = OnlyOfficeJwt.VerifiedCallback(http.Request.Headers.Authorization.ToString(), bodyToken, jwtSecret, DateTimeOffset.UtcNow);
            if (signed is null)
            {
                logger.LogWarning("OnlyOffice callback for a .{Extension} document on {Server} (link of user {UserId}) rejected: missing or invalid JWT",
                    ChatLogText.Extension(path), server, userId);
                return Results.Json(new { error = 1 }, statusCode: 403);
            }
            var payload = signed.Value.Deserialize<CallbackPayload>();
            if (payload is null)
                return Results.Json(new { error = 1 });

            // Status 2 = Dokumen siap disimpan (user selesai edit dan menutup dokumen)
            // Status 6 = Dokumen sedang diedit, tetapi user memicu forcesave atau autosave
            if (payload.Status is 2 or 6)
            {
                if (string.IsNullOrWhiteSpace(payload.Url))
                {
                    logger.LogWarning("OnlyOffice callback status {Status} but URL is empty", payload.Status);
                    return Results.Json(new { error = 1 });
                }

                // Only ever fetch from our own Document Server: the URL is reduced to the /cache/files/ path
                // and re-rooted on the configured server.
                var source = ResolveEditedFileUrl(cfg["OnlyOffice:ServerUrl"] ?? "http://localhost:8088", payload.Url);
                if (source is null)
                {
                    logger.LogWarning("OnlyOffice callback URL rejected (not a Document Server cache file)");
                    return Results.Json(new { error = 1 });
                }

                var cleanPath = path.Trim();
                var candidates = SaverCandidates(userId, payload.Users).ToList();
                // Someone who uses another NAS account by now would overwrite another file: they can't save this one. When
                // nobody is left the save is refused, and the Document Server keeps the edits: they are back when the
                // document is opened again with the same account.
                if (account is not null)
                    foreach (var id in candidates) svc.ExpectAccount(id, server, account);
                var closed = payload.Status == 2;
                var editors = KeptEdits.EditorsOf(signed.Value);
                if (OnlyOfficeJwt.FullCallback(signed.Value, bodyToken, jwtSecret, DateTimeOffset.UtcNow) is { } full) editors.UnionWith(KeptEdits.EditorsOf(full));
                var refusals = new Dictionary<Guid, NasFailure?>();
                var saver = await PickSaverAsync(svc, candidates, server, cleanPath, logger, ct, (id, failure) => refusals[id] = failure);
                if (saver is null)
                {
                    logger.LogWarning("OnlyOffice save of a .{Extension} document (key {Key}) on {Server} (link of user {UserId}) refused: no editor in the session may write it on the NAS",
                        ChatLogText.Extension(cleanPath), payload.Key, server, userId);
                    // Why it failed for someone who typed; the owner of the link may only have opened the document.
                    return await NotSavedAsync(KeptEdits.ReasonOf(refusals[candidates.Find(editors.Contains) is var typed && typed != Guid.Empty ? typed : candidates[0]]));
                }

                try
                {
                    // Unduh dokumen editan terbaru dari server ONLYOFFICE
                    using var response = await httpClient.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!response.IsSuccessStatusCode)
                    {
                        logger.LogError("Gagal mengunduh dokumen dari OnlyOffice URL: {StatusCode}", response.StatusCode);
                        return await NotSavedAsync(KeptEditReasons.NasError);
                    }

                    await using var fileStream = await response.Content.ReadAsStreamAsync(ct);
                    var dir = Path.GetDirectoryName(cleanPath)?.Replace('\\', '/') ?? "/";
                    if (string.IsNullOrWhiteSpace(dir)) dir = "/";
                    await svc.UploadAsync(saver.Value, server, dir, Path.GetFileName(cleanPath), fileStream, ct);
                    // This save is a write outside the /api/files group: drop the cached listings of the folder (size and
                    // mtime changed) and tell open Files pages, like every other write does.
                    await FilesRealtime.PushAsync(realtime, server, [dir]);

                    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == saver.Value, ct);
                    db.AuditLogs.Add(new AuditLog
                    {
                        ActorNik = user?.Nik,
                        Action = "files.onlyoffice_save",
                        Entity = "File",
                        EntityId = $"{server}:{path}",
                        CreatedAt = DateTime.UtcNow
                    });
                    await db.SaveChangesAsync(ct);
                    logger.LogInformation("Dokumen .{Extension} (key {Key}) di {Server} berhasil disimpan kembali oleh user {UserId} via OnlyOffice.",
                        ChatLogText.Extension(cleanPath), payload.Key, server, saver.Value);

                    // Status 2 closes the session: the new mtime gives the next opener a fresh key by itself.
                    // Status 6 keeps it open, so the saved state is mapped back to the running session's key.
                    if (payload.Status == 6 && !string.IsNullOrWhiteSpace(payload.Key))
                    {
                        var after = await svc.GetFileInfoAsync(saver.Value, server, cleanPath, ct);
                        OnlyOfficeDocKey.RememberForcesave(cache,
                            OnlyOfficeDocKey.Compute(OnlyOfficeDocKey.Secret(cfg), server, cleanPath, after.Mtime, after.Size, edit: true, account),
                            payload.Key);
                    }
                    await TrackAsync(k => k.SavedAsync(payload.Key ?? "", closed));
                    if (!closed) await TrackAsync(k => k.TellSaveAsync(signed.Value, server, cleanPath, saved: true));
                }
                catch (Exception ex)
                {
                    // no exception object or message: a NAS or I/O error may quote the path
                    logger.LogError("Gagal mengunggah dokumen editan OnlyOffice .{Extension} (key {Key}) di {Server} oleh user {UserId}: {Error}\n{Stack}",
                        ChatLogText.Extension(cleanPath), payload.Key, server, saver.Value, ChatLogText.Failure(ex), ex.StackTrace);
                    return await NotSavedAsync((ex as SynoException)?.Failure == NasFailure.AccountChanged ? KeptEditReasons.AccountChanged : KeptEditReasons.NasError);
                }

                async Task<IResult> NotSavedAsync(string reason)
                {
                    if (!string.IsNullOrWhiteSpace(payload.Key))
                        await TrackAsync(k => k.RefusedAsync(payload.Key, server, cleanPath, reason, editors, closed, editors.Count > 0 || KeptEdits.MayHaveChanged(signed.Value)));
                    if (!closed) await TrackAsync(k => k.TellSaveAsync(signed.Value, server, cleanPath, saved: false));
                    return Results.Json(new { error = 1 });
                }

                // Its own scope and never the caller's token: the answer to the Document Server must not depend on it.
                async Task TrackAsync(Func<KeptEdits, Task> action)
                {
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        await action(scope.ServiceProvider.GetRequiredService<KeptEdits>());
                    }
                    catch (Exception ex)
                    {
                        logger.LogError("Remembering the kept edits of document {Key} failed: {Error}", payload.Key, ChatLogText.Failure(ex));
                    }
                }
            }

            // ONLYOFFICE mengharapkan { error: 0 } sebagai respons sukses
            return Results.Json(new { error = 0 });
        });

        return app;
    }

    /// <summary>OnlyOffice:JwtSecret (env OnlyOffice__JwtSecret from Secret onlyoffice-jwt), or null when unset or too short.</summary>
    /// Shorter values would make the configs and callbacks forgeable, so they count as "not set up" (fail closed).
    internal static string? JwtSecret(IConfiguration cfg)
        => cfg["OnlyOffice:JwtSecret"] is { Length: >= MinJwtSecretLength } s ? s : null;

    internal const int MinJwtSecretLength = 32;

    /// The docserver checks this exp when the editor opens and when it reconnects, so it covers a long working
    /// day; reopening the editor fetches a fresh config.
    internal static readonly TimeSpan ConfigTokenLifetime = TimeSpan.FromHours(24);

    private static IResult CredentialRequired(string server) => Results.Json(new
    {
        code = "synology_credential_required",
        message = $"Synology credentials for server {server.ToUpperInvariant()} are not connected or invalid. Please connect your Synology account first in Files."
    }, statusCode: 401);

    private static string PublicServerUrl(IConfiguration cfg, HttpContext http)
    {
        var configured = cfg["OnlyOffice:PublicServerUrl"];
        if (!string.IsNullOrWhiteSpace(configured) && !configured.Contains("localhost")) return configured;
        var port = Uri.TryCreate(cfg["OnlyOffice:ServerUrl"] ?? "http://localhost:8088", UriKind.Absolute, out var u) && u.Port > 0 ? u.Port : 8088;
        return $"{http.Request.Scheme}://{http.Request.Host.Host}:{port}";
    }

    /// <summary>The editor config the docserver signs off on. View mode has no edit rights and no save callback.</summary>
    internal static JsonObject BuildConfig(string docType, string ext, string path, string key, bool canWrite,
        string downloadUrl, string callbackUrl, string userId, string userName)
    {
        var editorConfig = new JsonObject
        {
            ["mode"] = canWrite ? "edit" : "view",
            ["lang"] = "en",
            ["coEditing"] = new JsonObject { ["mode"] = "fast", ["change"] = true },
            ["user"] = new JsonObject { ["id"] = userId, ["name"] = userName },
            ["customization"] = new JsonObject
            {
                ["autosave"] = true,
                ["forcesave"] = canWrite,
                ["comments"] = canWrite,
                ["chat"] = true,
                ["zoom"] = 100,
                ["compactHeader"] = false,
                ["toolbarNoTabs"] = false
            }
        };
        if (canWrite) editorConfig["callbackUrl"] = callbackUrl;
        return new JsonObject
        {
            ["documentType"] = docType,
            ["document"] = new JsonObject
            {
                ["title"] = Path.GetFileName(path),
                ["url"] = downloadUrl,
                ["fileType"] = ext.TrimStart('.'),
                ["key"] = key,
                ["permissions"] = new JsonObject
                {
                    ["edit"] = canWrite,
                    ["download"] = true,
                    ["print"] = true,
                    ["comment"] = canWrite,
                    ["review"] = canWrite,
                    ["fillForms"] = canWrite
                }
            },
            ["editorConfig"] = editorConfig
        };
    }

    /// The link's opener first, then everyone the docserver lists as having edited in the session.
    internal static IEnumerable<Guid> SaverCandidates(Guid opener, IEnumerable<string>? users)
        => new[] { opener }.Concat((users ?? []).Select(u => Guid.TryParse(u, out var id) ? id : Guid.Empty))
            .Where(id => id != Guid.Empty).Distinct();

    /// <summary>The first candidate whose own NAS account may overwrite the file, or null.</summary>
    internal static async Task<Guid?> PickSaverAsync(IFileAccessService svc, IEnumerable<Guid> candidates, string server, string path, ILogger logger, CancellationToken ct,
        Action<Guid, NasFailure?>? refused = null)
    {
        foreach (var id in candidates)
            if (await CanWriteSafeAsync(svc, id, server, path, logger, ct, refused)) return id;
        return null;
    }

    /// Fails closed: a NAS error while checking (signed out, unreachable) skips that account.
    private static async Task<bool> CanWriteSafeAsync(IFileAccessService svc, Guid userId, string server, string path, ILogger logger, CancellationToken ct,
        Action<Guid, NasFailure?>? refused)
    {
        try
        {
            if (await svc.CanWriteAsync(userId, server, path, null, ct)) return true;
            refused?.Invoke(userId, null);   // the NAS says no
            return false;
        }
        catch (SynoException ex)
        {
            logger.LogInformation("OnlyOffice write check for user {UserId} on a .{Extension} document on {Server} failed: {Error}",
                userId, ChatLogText.Extension(path), server, ChatLogText.Failure(ex));
            refused?.Invoke(userId, ex.Failure);
            return false;
        }
    }

    private static string? GetDocumentType(string ext) => ext switch
    {
        ".docx" or ".doc" or ".rtf" or ".txt" or ".odt" => "word",
        ".xlsx" or ".xls" or ".csv" or ".ods" => "cell",
        ".pptx" or ".ppt" or ".odp" => "slide",
        _ => null
    };

    private static string GetMimeType(string ext) => ext switch
    {
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".doc" => "application/msword",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".xls" => "application/vnd.ms-excel",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".ppt" => "application/vnd.ms-powerpoint",
        ".csv" => "text/csv",
        _ => "application/octet-stream"
    };

    // Long enough for an editor left open over a weekend: the save callback carries the same link.
    private static readonly TimeSpan FileLinkLifetime = TimeSpan.FromDays(7);

    /// These links act as the user's NAS credential for whoever holds them, so they are signed
    /// with a server secret (derived from Jwt:Key) — never a constant that ships in the source.
    internal static byte[] LinkKey(IConfiguration cfg) => HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(cfg["Jwt:Key"] ?? throw new InvalidOperationException("Jwt:Key is required")),
        Encoding.UTF8.GetBytes("ipop-onlyoffice-file-link-v2"));

    /// <summary>
    /// The NAS account an ONLYOFFICE link belongs to, or null when it makes no difference: "/home" is another folder for
    /// every account, any other path is the same file for all of them.
    /// </summary>
    internal static string? HomeAccount(string path, string? account)
        => FilePaths.IsSameOrUnder(path, "/home") && !string.IsNullOrWhiteSpace(account) ? account.Trim() : null;

    /// Without an account the text is the one of older links, so an editor that was open during an update can still save.
    internal static string CreateFileToken(byte[] key, Guid userId, string server, string path, long exp, string? account = null)
    {
        var raw = $"{userId:N}\n{server}\n{path}\n{exp}" + (account is null ? "" : $"\naccount:{account}");
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(raw)));
    }

    private static bool ValidateFileToken(byte[] key, Guid userId, string server, string path, long? exp, string token, string? account = null)
    {
        if (string.IsNullOrWhiteSpace(token) || exp is null) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp.Value) return false;
        var expected = CreateFileToken(key, userId, server, path, exp.Value, account);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token));
    }

    /// The Document Server names the edited file by a URL under /cache/files/ (possibly behind the
    /// public proxy prefix). Keep only that path + query and point it at the internal server.
    internal static Uri? ResolveEditedFileUrl(string serverUrl, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var given) || given.Scheme is not ("http" or "https")) return null;
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var server)) return null;
        var path = given.AbsolutePath;
        var at = path.IndexOf("/cache/files/", StringComparison.Ordinal);
        if (at < 0 || path.Contains("/../", StringComparison.Ordinal)) return null;
        return new Uri(server, path[at..] + given.Query);
    }

    private record CallbackPayload(
        [property: JsonPropertyName("status")] int Status,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("users")] List<string>? Users,
        [property: JsonPropertyName("key")] string? Key
    );
}
