using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

// Shapes for the Files conflict, restore and Recycle Bin flows (audit item 62, B-4/B-5/B-9).

/// <summary>One side of a name clash: the file or folder that is already there, or the one arriving.</summary>
public sealed record ConflictSide(bool IsDir, long Size, long Mtime, int? Items);

/// <summary>
/// A source item whose name is already taken in its destination folder. <c>RecycleBin</c> is true only when a test delete
/// proved that the destination share's Recycle Bin is on, i.e. that "Replace" can be undone. <c>ExistingName</c> is the name as the
/// destination spells it (a NAS may differ in letter case); <c>KeepBothName</c> is what "Keep both" would call the incoming item.
/// </summary>
public sealed record PlacementConflict(string Path, string Name, string DestDir, string ExistingName, string KeepBothName, ConflictSide Incoming, ConflictSide Existing, bool RecycleBin)
{
    /// <summary>The item already sits in that folder (a copy into its own folder): only "keep both" makes sense.</summary>
    public bool Self => FilePaths.SamePath(FilePaths.ParentOf(Path), DestDir);

    /// <summary>The existing item is the incoming one's folder (or an ancestor of it): replacing it would delete the incoming item too.</summary>
    public bool InsideExisting => FilePaths.IsSameOrUnder(Path, FilePaths.Combine(DestDir, ExistingName));

    /// <summary>"Replace" is not on offer: it would delete the incoming item itself.</summary>
    public bool CannotReplace => Self || InsideExisting;
}

/// <summary>
/// What to move or copy. <c>Replace</c> and <c>KeepBoth</c> hold the source paths the user decided on;
/// a clash that is in neither set stops the whole request before anything is touched. <c>CleanupEmpty</c>
/// are source folders whose contents were merged into an existing folder: removed after a move, but only
/// when nothing is left in them. <c>ReplaceWithoutBin</c> are the <c>Replace</c> paths whose user confirmed that the old copy
/// cannot be kept (no Recycle Bin that could be confirmed); without that confirmation such a Replace is refused.
/// </summary>
public sealed record PlaceSpec(IReadOnlyList<string> Paths, string? DestDir, bool Move, bool Restore,
    IReadOnlyCollection<string> Replace, IReadOnlyCollection<string> KeepBoth, IReadOnlyList<string> CleanupEmpty,
    IReadOnlyCollection<string>? ReplaceWithoutBin = null);

public sealed record PlaceResult(int Placed, int Replaced, int KeptBoth, int Skipped, bool UsedRecycleBin);

public sealed record EmptyBinResult(int Deleted, int Failed, int Total);

/// <summary>How an upload treats a name that is already taken.</summary>
public enum UploadConflict { Fail, Replace, KeepBoth, ReplaceWithoutBin }

/// <summary>Names that are already taken and were not decided: nothing has been changed on the NAS.</summary>
public sealed class FileConflictException(IReadOnlyList<string> names)
    : Exception($"Already exists: {string.Join(", ", names.Take(3))}")
{
    public IReadOnlyList<string> Names { get; } = names;
}

/// <summary>A request the placement rules refuse (bad path, folder into itself, …); <c>Code</c> is stable for clients.</summary>
public sealed class FilePlacementException(string code, string message, int status = 400) : Exception(message)
{
    public string Code { get; } = code;
    /// <summary>HTTP status for the client: 400 for a refused request, 409 for something that needs a decision, 502 when the NAS left work half done.</summary>
    public int Status { get; } = status;
}
