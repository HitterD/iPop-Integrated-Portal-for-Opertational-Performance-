using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// Upload without overwrite, and the Recycle Bin of one share (audit item 62, B-4/B-9).
public sealed partial class FilePlacement
{
    /// <summary>
    /// Uploads one file and returns the name it was stored under. <see cref="UploadConflict.Fail"/> throws
    /// <see cref="FileConflictException"/> when the name is taken; Replace sends the old file to the share's
    /// Recycle Bin first; KeepBoth stores "name (2).ext".
    /// </summary>
    public async Task<string> UploadAsync(Guid userId, string server, string dir, string filename, Stream content, UploadConflict mode, CancellationToken ct)
    {
        var name = Path.GetFileName(filename);
        var start = content.CanSeek ? content.Position : 0;
        if (mode is UploadConflict.Replace or UploadConflict.ReplaceWithoutBin)
        {
            var there = (await ListOrEmptyAsync(userId, server, dir, ct)).FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (there is { IsDir: true }) throw new FilePlacementException("name_is_folder", $"A folder named \"{name}\" is already there.");
            if (there is null)
            {
                await files.UploadAsync(userId, server, dir, name, content, overwrite: false, ct);
                return name;
            }
            if (await ConfirmRecycleBinAsync(userId, server, dir, ct))
            {
                await files.DeleteManyAsync(userId, server, [there.Path], ct); // the old version lands in #recycle...
                await ConfirmInBinAsync(userId, server, there.Path, ct);       // ...and is proven to be there before anything is written
                await files.UploadAsync(userId, server, dir, name, content, overwrite: false, ct);
                return name;
            }
            if (mode != UploadConflict.ReplaceWithoutBin)
                throw new FilePlacementException("no_recycle_bin", $"The old “{name}” can't be kept: this share's Recycle Bin could not be confirmed. Confirm that it may be replaced for good, or keep both.", 409);
            await files.UploadAsync(userId, server, dir, name, content, overwrite: true, ct); // confirmed by the user: plain replace
            return name;
        }

        var attempt = name;
        if (mode == UploadConflict.KeepBoth)
        {
            var taken = (await ListOrEmptyAsync(userId, server, dir, ct)).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            attempt = FilePaths.UniqueName(name, taken, isDir: false);
            for (var tries = 0; ; tries++)
            {
                try { await files.UploadAsync(userId, server, dir, attempt, content, overwrite: false, ct); return attempt; }
                catch (SynoException ex) when (ex.Code == HttpSynologyGateway.FileExists && content.CanSeek && tries < 4)
                {
                    taken.Add(attempt); // someone took that name meanwhile: try the next number
                    attempt = FilePaths.UniqueName(name, taken, isDir: false);
                    content.Position = start;
                }
            }
        }

        try { await files.UploadAsync(userId, server, dir, attempt, content, overwrite: false, ct); }
        catch (SynoException ex) when (ex.Code == HttpSynologyGateway.FileExists) { throw new FileConflictException([name]); }
        return attempt;
    }

    /// <summary>
    /// Deletes the items of one share's Recycle Bin for good, in batches (one DSM call per batch). <paramref name="only"/>
    /// limits it to what the user saw in the confirmation, so items deleted after that stay.
    /// </summary>
    public async Task<EmptyBinResult> EmptyBinAsync(Guid userId, string server, string share, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        var shareName = (share ?? "").Trim().Trim('/');
        if (shareName.Length == 0 || shareName.Contains('/') || shareName.Contains('\\') || shareName is "." or ".." || shareName.Equals(FilePaths.Recycle, StringComparison.OrdinalIgnoreCase))
            throw new FilePlacementException("invalid_share", "Choose one share to empty.");
        var bin = FilePaths.Combine("/" + shareName, FilePaths.Recycle);
        var items = (await ListOrEmptyAsync(userId, server, bin, ct)).Select(i => i.Path).ToList();
        if (only is not null)
        {
            var wanted = only.Select(FilePaths.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
            items = items.Where(p => wanted.Contains(FilePaths.Normalize(p))).ToList();
        }

        var deleted = 0;
        var failed = 0;
        foreach (var batch in items.Chunk(DeleteBatch))
        {
            try { await files.DeleteManyAsync(userId, server, batch, ct); deleted += batch.Length; }
            catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None && batch.Length > 1)
            {
                foreach (var path in batch) // one bad item must not hide the rest: find out which one it was
                {
                    try { await files.DeleteManyAsync(userId, server, [path], ct); deleted++; }
                    catch (SynoException e) when (!e.IsAuthFailure && e.Failure == NasFailure.None) { failed++; }
                }
            }
            catch (SynoException ex) when (!ex.IsAuthFailure && ex.Failure == NasFailure.None) { failed += batch.Length; }
        }
        return new EmptyBinResult(deleted, failed, items.Count);
    }
}
