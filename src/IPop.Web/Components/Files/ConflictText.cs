using IPop.Web.Services;

namespace IPop.Web.Components.Files;

/// <summary>The words of the name-conflict dialog (approved mockup, audit item 62): one place so desktop and phone say the same.</summary>
public static class ConflictText
{
    private static string Items(int n) => n == 1 ? "1 item" : $"{n} items";

    public static string Title(ConflictPrompt p)
    {
        var c = p.Conflict;
        var folder = c.Incoming.IsDir ? "A folder " : "";
        var name = $"“{c.Name}”";
        if (p.Verb == ConflictVerb.PutBack) return $"{folder}{name} is already in its old folder";
        return $"{folder}{name} is already in {p.DestLabel}";
    }

    public static string Subtitle(ConflictPrompt p)
    {
        var verb = p.Verb switch
        {
            ConflictVerb.Upload => $"Uploading {(p.ItemCount == 1 ? "1 file" : $"{p.ItemCount} files")} to {p.DestLabel}",
            ConflictVerb.Move => $"Moving {Items(p.ItemCount)} to {p.DestLabel}",
            ConflictVerb.Copy => $"Copying {Items(p.ItemCount)} to {p.DestLabel}",
            _ => $"Putting back {Items(p.ItemCount)}",
        };
        return p.OfTotal > 1 ? $"{verb} · conflict {p.Index} of {p.OfTotal}" : verb;
    }

    /// <summary>The phone sheet's title is short; the full sentence is its first line.</summary>
    public static string SheetTitle(ConflictPrompt p) => p.Verb == ConflictVerb.PutBack ? "Already in its old folder" : $"Already in {p.DestLabel}";

    public static string SheetLead(ConflictPrompt p) => p.Verb switch
    {
        ConflictVerb.Upload => $"“{p.Conflict.Name}” is already in this folder. {Subtitle(p)}.",
        _ => $"{Title(p)}. {Subtitle(p)}.",
    };

    public static string ExistingLabel(ConflictPrompt p) => p.Verb == ConflictVerb.PutBack ? $"In {p.Conflict.DestDir.Trim('/').Split('/').Last()} now" : $"In {p.DestLabel} now";

    public static string IncomingLabel(ConflictPrompt p, bool phone) => p.Verb switch
    {
        ConflictVerb.Upload => phone ? "Yours" : "The one you are uploading",
        ConflictVerb.Move => "The one you are moving",
        ConflictVerb.Copy => "The one you are copying",
        _ => "From the Recycle Bin",
    };

    /// <summary>"2 MB · modified 30 Oct 2026, 17:07"; a folder shows its item count instead of a size.</summary>
    public static string Meta(ConflictSideDto s, string modified = "modified")
    {
        var size = s.IsDir ? (s.Items is { } n ? Items(n) : "Folder") : s.Size > 0 ? FileKinds.Size(s.Size) : "";
        var when = s.Mtime > 0 ? $"{modified} {DateTimeOffset.FromUnixTimeSeconds(s.Mtime).ToLocalTime():d MMM yyyy, HH:mm}" : "";
        return string.Join(" · ", new[] { size, when }.Where(x => x.Length > 0));
    }

    /// <summary>Which side carries the "Newer" badge; none when a date is unknown or they are equal.</summary>
    public static (bool Existing, bool Incoming) Newer(ConflictDto c)
        => c.Existing.Mtime <= 0 || c.Incoming.Mtime <= 0 ? (false, false)
         : (c.Existing.Mtime > c.Incoming.Mtime, c.Incoming.Mtime > c.Existing.Mtime);

    public static bool IsMerge(ConflictDto c) => c.Incoming.IsDir && c.Existing.IsDir;

    public static string Replace(ConflictPrompt p)
    {
        var c = p.Conflict;
        if (IsMerge(c)) return $"The contents of yours are merged into the folder in {p.DestLabel}. You are asked about each file that is in both.";
        var what = c.Incoming.IsDir != c.Existing.IsDir ? "Yours replaces it." : p.Verb switch
        {
            ConflictVerb.PutBack => $"The deleted copy overwrites the file in {p.DestLabel}.",
            _ => $"Your file overwrites the one in {p.DestLabel}.",
        };
        return $"{what} {BinNote(c)}";
    }

    private static string BinNote(ConflictDto c)
        => c.RecycleBin ? "The old one goes to the Recycle Bin first, so you can put it back."
                        : "This share's Recycle Bin could not be confirmed, so the old one can't be brought back. You are asked to confirm.";

    public static string Keep(ConflictPrompt p) => p.Verb switch
    {
        ConflictVerb.PutBack => $"The deleted copy comes back as “{p.Conflict.KeepBothName}”.",
        ConflictVerb.Upload => $"Yours is saved as “{p.Conflict.KeepBothName}”.",
        ConflictVerb.Copy => $"Yours is copied as “{p.Conflict.KeepBothName}”.",
        _ => $"Yours is moved as “{p.Conflict.KeepBothName}”.",
    };

    public static string Skip(ConflictPrompt p) => p.Verb switch
    {
        ConflictVerb.PutBack => "It stays in the Recycle Bin.",
        ConflictVerb.Upload => $"Leave the file in {p.DestLabel} as it is and don't upload this one.",
        ConflictVerb.Copy => p.Conflict.Incoming.IsDir ? "Don't copy this folder. The other items still copy." : "Don't copy this file. The other items still copy.",
        _ => p.Conflict.Incoming.IsDir ? "Don't move this folder. The other items still move." : "Don't move this file. The other items still move.",
    };

    public static string Stop(ConflictVerb verb) => verb switch
    {
        ConflictVerb.Upload => "Stop upload",
        ConflictVerb.Move => "Stop moving",
        ConflictVerb.Copy => "Stop copying",
        _ => "Cancel",
    };

    /// <summary>"Do the same for the other conflict(s)": only offered when more are to come.</summary>
    public static bool CanApplyToRest(ConflictPrompt p) => p.OfTotal > p.Index || p.Conflict.Existing.IsDir && p.Conflict.Incoming.IsDir;
}
