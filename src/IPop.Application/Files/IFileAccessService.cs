namespace IPop.Application.Files;

public record CredentialDto(string Server, bool HasCredential, bool IsInvalid, string? Username);

/// <summary>
/// Outcome of one site in a sign-in-everywhere attempt. Status: connected | rejected | unreachable | blocked.
/// <c>Code</c> is the <see cref="NasFailures.Code"/> of the cause ("ok" when connected).
/// </summary>
public record SiteConnectResult(string Server, string Status, string? Error, string Code = "ok");

/// <summary>Result of checking and storing one credential; <c>Code</c> is a <see cref="NasFailures.Code"/>.</summary>
public record CredentialCheck(bool Ok, string? Error, string Code)
{
    public static readonly CredentialCheck Success = new(true, null, "ok");
}

public interface IFileAccessService
{
    Task<(bool Ok, string? Error)> SetCredentialAsync(Guid userId, string server, string username, string password, CancellationToken ct);
    /// <summary>Same as <see cref="SetCredentialAsync"/>, with a structured failure code for the client.</summary>
    async Task<CredentialCheck> CheckCredentialAsync(Guid userId, string server, string username, string password, CancellationToken ct)
    {
        var (ok, error) = await SetCredentialAsync(userId, server, username, password, ct);
        return ok ? CredentialCheck.Success : new CredentialCheck(false, error, "nas_error");
    }
    /// <summary>
    /// Tries one username/password against every plant NAS at once and stores it wherever it is
    /// accepted. A site that rejects it keeps whatever credential it already had.
    /// </summary>
    Task<IReadOnlyList<SiteConnectResult>> ConnectAllAsync(Guid userId, string username, string password, CancellationToken ct);
    /// <summary>
    /// Same, but only on <paramref name="servers"/> (the page skips sites that are blocked or not answering,
    /// BIGIS #55). Null or empty means every plant site.
    /// </summary>
    Task<IReadOnlyList<SiteConnectResult>> ConnectSitesAsync(Guid userId, IReadOnlyCollection<string>? servers, string username, string password, CancellationToken ct)
        => ConnectAllAsync(userId, username, password, ct);
    Task<(bool Found, CredentialDto? Credential)> GetCredentialAsync(Guid userId, string server, CancellationToken ct);
    Task<IReadOnlyList<CredentialDto>> ListCredentialsAsync(Guid userId, CancellationToken ct);
    Task ClearCredentialAsync(Guid userId, string server, CancellationToken ct);
    Task<IReadOnlyList<string>> ListSharesAsync(Guid userId, string server, CancellationToken ct);
    Task<IReadOnlyList<SynoItem>> ListFolderAsync(Guid userId, string server, string path, CancellationToken ct);
    /// <summary>The same listing for a screen someone is waiting at: while the NAS is known to be down it fails at once.
    /// Running jobs use <see cref="ListFolderAsync"/>, which keeps trying.</summary>
    Task<IReadOnlyList<SynoItem>> BrowseFolderAsync(Guid userId, string server, string path, CancellationToken ct)
        => ListFolderAsync(userId, server, path, ct);
    /// <summary>One page of a folder (DSM offset/limit). The default lists in full and slices; the real service pages on the NAS.</summary>
    async Task<SynoListPage> ListFolderPageAsync(Guid userId, string server, string path, int offset, int limit, CancellationToken ct)
        => SynoListPage.Slice(await ListFolderAsync(userId, server, path, ct), offset, limit);
    Task<Stream> DownloadAsync(Guid userId, string server, string path, CancellationToken ct);
    /// <summary>DSM's small thumbnail of a picture or PDF (the preview pane); null when the NAS has none. Never the file.</summary>
    Task<SynoThumb?> ThumbAsync(Guid userId, string server, string path, CancellationToken ct) => Task.FromResult<SynoThumb?>(null);
    Task UploadAsync(Guid userId, string server, string dir, string filename, Stream content, CancellationToken ct);
    /// <summary>Upload with an explicit overwrite choice; <c>false</c> throws <see cref="SynoException"/> (Code 414) when the name is taken.</summary>
    Task UploadAsync(Guid userId, string server, string dir, string filename, Stream content, bool overwrite, CancellationToken ct)
        => overwrite ? UploadAsync(userId, server, dir, filename, content, ct)
            : throw new NotSupportedException("Upload without overwrite is not supported by this service.");
    /// <summary>Copy/move that waits for the NAS task to finish and throws when the NAS reports an error.</summary>
    Task CopyMoveAndWaitAsync(Guid userId, string server, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
        => CopyMoveAsync(userId, server, paths, destDir, removeSrc, overwrite, ct);
    /// <summary>Creates the folder and its missing parents.</summary>
    Task EnsureFolderAsync(Guid userId, string server, string folderPath, CancellationToken ct)
        => throw new NotSupportedException();
    /// <summary>Deletes several paths in one NAS call.</summary>
    async Task DeleteManyAsync(Guid userId, string server, IReadOnlyList<string> paths, CancellationToken ct)
    {
        foreach (var p in paths) await DeleteAsync(userId, server, p, ct);
    }
    Task RenameAsync(Guid userId, string server, string path, string name, CancellationToken ct);
    Task CreateFolderAsync(Guid userId, string server, string folderPath, string name, CancellationToken ct);
    Task DeleteAsync(Guid userId, string server, string path, CancellationToken ct);
    Task CopyMoveAsync(Guid userId, string server, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct);
    Task<SynoShareLink> CreateSharingLinkAsync(Guid userId, string server, string path, string? password, int? expiresInDays, CancellationToken ct);
    Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(Guid userId, string server, string? path, CancellationToken ct);
    Task DeleteSharingLinkAsync(Guid userId, string server, string id, CancellationToken ct);
    Task<SynoStorageInfo> GetStorageInfoAsync(Guid userId, string server, CancellationToken ct);
    /// <summary>Size, mtime and DSM's write flag of one file, read with the user's own NAS session.</summary>
    Task<SynoFileInfo> GetFileInfoAsync(Guid userId, string server, string path, CancellationToken ct)
        => throw new NotSupportedException("File info is not supported by this service.");
    /// <summary>
    /// Whether the user's NAS account may overwrite <paramref name="path"/> (DSM CheckPermission, with the
    /// ACL write flag as fallback when DSM cannot answer). Fails closed: unknown means false.
    /// </summary>
    Task<bool> CanWriteAsync(Guid userId, string server, string path, SynoFileInfo? known, CancellationToken ct)
        => Task.FromResult(false);
    Task<string> SearchStartAsync(Guid userId, string server, IReadOnlyList<string> folderPaths, string pattern, CancellationToken ct)
        => throw new NotSupportedException();
    Task<SynoSearchPage> SearchListAsync(Guid userId, string server, string taskId, int offset, int limit, CancellationToken ct)
        => throw new NotSupportedException();
    Task SearchStopAsync(Guid userId, string server, string taskId, CancellationToken ct) => Task.CompletedTask;
    /// <summary>Per-site status for the four plant NAS, from what the API actually saw (BIGIS #55 F).</summary>
    Task<IReadOnlyList<SiteStatus>> GetSiteStatusesAsync(Guid userId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SiteStatus>>([]);
    /// <summary>Ensures a live session for one site (may sign in), then returns its status.</summary>
    Task<SiteStatus> CheckSiteAsync(Guid userId, string server, CancellationToken ct)
        => Task.FromResult(new SiteStatus(server, SiteStates.Unchecked, null, null, null));
    /// <summary>
    /// Everything this instance does from now on for the user on this site must run with this NAS account; with another one it
    /// fails (<see cref="NasFailure.AccountChanged"/>). For work that was asked for earlier, like a queued transfer.
    /// </summary>
    void ExpectAccount(Guid userId, string server, string account) { }
    void DropSession(Guid userId, string server);
    void DropAllSessions(Guid userId);

    // ── Service account ──────────────────────────────────────────────────────
    bool HasServiceAccount { get; }
    string? ServiceServer { get; }

    Task<Stream> DownloadAsServiceAsync(string path, CancellationToken ct);
    Task UploadAsServiceAsync(string dir, string filename, Stream content, CancellationToken ct);
    Task DeleteAsServiceAsync(string path, CancellationToken ct) => throw new NotSupportedException();
}
