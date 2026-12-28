using System.IO.Compression;
using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>An item could not be read from the NAS: the download stops instead of handing back a zip with it missing (audit item 62, B-8).</summary>
public sealed class BulkZipException(string path, string reason, Exception inner)
    : Exception($"Could not read \"{FilePaths.NameOf(path)}\": {reason}", inner)
{
    public string Path { get; } = path;
}

/// <summary>Builds the zip for "Download as zip". DSM sends a folder as a zip stream, so that entry is named with ".zip".</summary>
public static class BulkZip
{
    public sealed record Outcome(int Added, bool TooLarge);

    public static async Task<Outcome> BuildAsync(IFileAccessService files, Guid userId, string server, IReadOnlyList<string> paths,
        Stream output, long maxBytes, CancellationToken ct)
    {
        var folders = await FolderPathsAsync(files, userId, server, paths, ct);
        var added = 0;
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (output.Length > maxBytes) return new Outcome(added, true);
            var path = FilePaths.Normalize(raw);
            try
            {
                await using var source = await files.DownloadAsync(userId, server, path, ct);
                var name = FilePaths.NameOf(path);
                if (folders.Contains(path)) name += ".zip";
                // Two items with the same name from different folders must not collide.
                name = FilePaths.UniqueName(name, names, isDir: false);
                names.Add(name);
                var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                await using var target = entry.Open();
                await source.CopyToAsync(target, ct);
                added++;
            }
            catch (SynoException ex) when (!ex.IsAuthFailure)
            {
                throw new BulkZipException(path, Reason(ex), ex);
            }
            // The connection dropped or stalled in the middle of a file: a handled failure with the file name, not a 500.
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new BulkZipException(path, "the connection to the NAS dropped while reading it.", ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new BulkZipException(path, "the NAS took too long to send it. Try fewer files.", ex);
            }
        }
        return new Outcome(added, false);
    }

    /// <summary>Which of the paths are folders, from one listing per parent. Not knowing is fine: the entry just lacks ".zip".</summary>
    private static async Task<HashSet<string>> FolderPathsAsync(IFileAccessService files, Guid userId, string server, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in paths.Select(p => FilePaths.ParentOf(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var item in await files.ListFolderAsync(userId, server, parent, ct))
                    if (item.IsDir) folders.Add(FilePaths.Normalize(item.Path));
            }
            catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None) { /* names only */ }
        }
        return folders;
    }

    private static string Reason(SynoException ex) => ex.Failure == NasFailure.Unreachable ? "the NAS did not answer."
        : ex.Failure == NasFailure.AccountChanged ? "the NAS account was changed meanwhile. Try again."
        : ex.Code switch
    {
        408 => "it is no longer there.",
        105 or 407 => "you don't have permission to read it.",
        _ => $"the NAS refused it{(ex.Code is { } c ? $" (code {c})" : "")}.",
    };
}
