namespace IPop.Application.Files;

/// <summary>One NAS entry. <paramref name="Crtime"/> (created) and <paramref name="Owner"/> (DSM owner, not the last editor) are 0 / null when DSM did not send them.</summary>
public record SynoItem(string Name, string Path, bool IsDir, long Size, long Mtime, long Crtime = 0, string? Owner = null);
public record SynoShareLink(string Id, string Url, string Path, DateTime? DateExpired, bool HasPassword);
/// <summary>
/// One file's FileStation info. <c>AclWrite</c> is DSM's effective write right for the signed-in user
/// (null when DSM did not report it).
/// </summary>
public record SynoFileInfo(string Path, long Size, long Mtime, bool? AclWrite);
/// <summary>A small picture DSM made of a file (SYNO.FileStation.Thumb), never the file itself.</summary>
public record SynoThumb(byte[] Bytes, string Mime);
public record SynoStorageInfo(string Server, long UsedBytes, long TotalBytes, long FreeBytes);
/// <summary>One page of a running FileStation search; <c>Finished</c> once the NAS has walked the whole tree.</summary>
public record SynoSearchPage(IReadOnlyList<SynoItem> Items, int Total, bool Finished);

public class SynoException : Exception
{
    public int? Code { get; }
    /// <summary>The user must sign in (again): wrong password, disabled account or nothing stored. Maps to 401.</summary>
    public bool IsAuthFailure { get; }
    public bool IsSessionExpired { get; }
    /// <summary>Why it failed; <see cref="NasFailure.None"/> for plain FileStation errors.</summary>
    public NasFailure Failure { get; }
    /// <summary>Why the NAS gave no usable answer (<see cref="NasCause"/> code), or null when not known.</summary>
    public string? Cause { get; init; }
    /// <summary>No connection could be opened at all (<see cref="NasCause.IsNoConnection"/>).</summary>
    public bool NoConnection { get; init; }

    /// <param name="authFailure">A refused DSM sign-in; <paramref name="code"/> picks the <see cref="Failure"/>.</param>
    /// <param name="failure">Explicit cause; overrides the code mapping.</param>
    public SynoException(string message, int? code = null, bool authFailure = false, bool sessionExpired = false,
        NasFailure failure = NasFailure.None) : base(message)
    {
        Code = code;
        IsSessionExpired = sessionExpired;
        Failure = failure != NasFailure.None ? failure : authFailure ? NasFailures.FromAuthCode(code) : NasFailure.None;
        IsAuthFailure = Failure.NeedsSignIn();
    }

    /// <summary>Stable code for the Web client.</summary>
    public string FailureCode => Failure == NasFailure.None ? "nas_error" : Failure.Code();
}

public interface ISynologyGateway
{
    Task<string> AuthAsync(string server, string username, string password, CancellationToken ct);
    /// <summary>Ends this one session on the NAS.</summary>
    Task LogoutAsync(string server, string sid, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<string>> ListSharesAsync(string server, string sid, CancellationToken ct);
    Task<IReadOnlyList<SynoItem>> ListFolderAsync(string server, string sid, string path, CancellationToken ct);
    Task<Stream> DownloadAsync(string server, string sid, string path, CancellationToken ct);
    /// <summary>DSM's own thumbnail of a picture (or a PDF's first page where the NAS makes one); null when it has none.</summary>
    Task<SynoThumb?> GetThumbAsync(string server, string sid, string path, CancellationToken ct) => Task.FromResult<SynoThumb?>(null);
    Task UploadAsync(string server, string sid, string dir, string filename, Stream content, CancellationToken ct);
    Task DeleteAsync(string server, string sid, string path, CancellationToken ct);

    Task RenameAsync(string server, string sid, string path, string name, CancellationToken ct);
    Task CreateFolderAsync(string server, string sid, string folderPath, string name, CancellationToken ct);
    Task CopyMoveAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct);
    Task<SynoShareLink> CreateSharingLinkAsync(string server, string sid, string path, string? password, int? expiresInDays, CancellationToken ct);
    Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(string server, string sid, CancellationToken ct);
    Task DeleteSharingLinkAsync(string server, string sid, string id, CancellationToken ct);
    Task<SynoStorageInfo> GetStorageInfoAsync(string server, string sid, CancellationToken ct);

    // Audit item 62 (B-4, B-5, B-9): no silent overwrite, restore to the original folder, batched delete.
    // Default bodies keep test doubles compiling.
    /// <summary>
    /// Upload that refuses to replace a file of the same name (<paramref name="overwrite"/> false): the NAS
    /// answers 414 (or <c>blSkip</c>) and this throws <see cref="SynoException"/> with <see cref="SynoException.Code"/> 414.
    /// </summary>
    Task UploadAsync(string server, string sid, string dir, string filename, Stream content, bool overwrite, CancellationToken ct)
        => overwrite ? UploadAsync(server, sid, dir, filename, content, ct)
            : throw new NotSupportedException("Upload without overwrite is not supported by this gateway.");
    /// <summary>Copy/move that returns once the NAS has finished (or a bounded wait ran out), and throws on a task error.</summary>
    Task CopyMoveAndWaitAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct)
        => CopyMoveAsync(server, sid, paths, destDir, removeSrc, overwrite, ct);
    /// <summary>Creates the folder and any missing parents; no error when it exists already.</summary>
    Task EnsureFolderAsync(string server, string sid, string folderPath, CancellationToken ct)
        => throw new NotSupportedException("Creating nested folders is not supported by this gateway.");
    /// <summary>One DSM Delete call for several paths (a share with a Recycle Bin moves them there).</summary>
    async Task DeleteManyAsync(string server, string sid, IReadOnlyList<string> paths, CancellationToken ct)
    {
        foreach (var p in paths) await DeleteAsync(server, sid, p, ct);
    }

    // ONLYOFFICE (audit item 62, B-3/B-7): size + mtime build the document key, and the editor only opens
    // in edit mode for users the NAS lets write the file. Default bodies keep test doubles compiling.
    Task<SynoFileInfo> GetFileInfoAsync(string server, string sid, string path, CancellationToken ct)
        => throw new NotSupportedException("File info is not supported by this gateway.");
    /// <summary>SYNO.FileStation.CheckPermission: true/false, or null when DSM could not answer the question.</summary>
    Task<bool?> CanWriteAsync(string server, string sid, string dir, string filename, CancellationToken ct)
        => Task.FromResult<bool?>(false);

    // SYNO.FileStation.Search runs as a task on the NAS: start it, page through results while it
    // walks the tree, clean it up when the user cancels. Default bodies keep test doubles compiling.
    Task<string> SearchStartAsync(string server, string sid, IReadOnlyList<string> folderPaths, string pattern, CancellationToken ct)
        => throw new NotSupportedException("Search is not supported by this gateway.");
    Task<SynoSearchPage> SearchListAsync(string server, string sid, string taskId, int offset, int limit, CancellationToken ct)
        => throw new NotSupportedException("Search is not supported by this gateway.");
    Task SearchStopAsync(string server, string sid, string taskId, CancellationToken ct) => Task.CompletedTask;
}
