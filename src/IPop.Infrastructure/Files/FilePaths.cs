using System.Text.RegularExpressions;

namespace IPop.Infrastructure.Files;

/// <summary>NAS path helpers for the Files conflict flows. A path is "/share/folder/file"; a share's Recycle Bin is "/share/#recycle".</summary>
public static partial class FilePaths
{
    public const string Recycle = "#recycle";

    public static string Normalize(string path)
    {
        var p = (path ?? "").Trim().Replace('\\', '/');
        if (p.Length == 0) return "/";
        if (!p.StartsWith('/')) p = "/" + p;
        p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }

    public static string NameOf(string path)
    {
        var p = Normalize(path);
        return p[(p.LastIndexOf('/') + 1)..];
    }

    public static string ParentOf(string path)
    {
        var p = Normalize(path);
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    public static string Combine(string dir, string name) => Normalize(dir) == "/" ? "/" + name : Normalize(dir) + "/" + name;

    /// <summary>"/share" for "/share/a/b"; "/" when there is no share part.</summary>
    public static string ShareOf(string path)
    {
        var p = Normalize(path);
        var i = p.IndexOf('/', 1);
        return p == "/" ? "/" : i < 0 ? p : p[..i];
    }

    public static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> itself or sits anywhere below it.</summary>
    public static bool IsSameOrUnder(string path, string folder)
    {
        var p = Normalize(path);
        var f = Normalize(folder);
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f == "/" ? "/" : f + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Where a Recycle Bin item came from. DSM mirrors the original path under the share's bin:
    /// "/sja/#recycle/KPI/2026/a.xlsx" was "/sja/KPI/2026/a.xlsx", so it goes back into "/sja/KPI/2026".
    /// Returns null when the path is not inside a Recycle Bin (or is the bin itself).
    /// </summary>
    public static string? RestoreDir(string path)
    {
        var parts = Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !parts[1].Equals(Recycle, StringComparison.OrdinalIgnoreCase)) return null;
        if (parts.Any(x => x is "." or "..")) return null;
        var rel = parts.Skip(2).SkipLast(1);
        return "/" + string.Join('/', new[] { parts[0] }.Concat(rel));
    }

    /// <summary>Where DSM keeps a deleted item: "/sja/a/b.txt" goes to "/sja/#recycle/a/b.txt".</summary>
    public static string BinPathOf(string path)
    {
        var p = Normalize(path);
        var share = ShareOf(p);
        return share + "/" + Recycle + p[share.Length..];
    }

    /// <summary>"Report.xlsx" → "Report (2).xlsx"; a name already numbered moves on to the next number. Folders and dotfiles get no extension split.</summary>
    public static string UniqueName(string name, IEnumerable<string> taken, bool isDir)
    {
        var used = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(name)) return name;
        var ext = isDir ? "" : ExtensionOf(name);
        var stem = name[..^ext.Length];
        if (stem.Length == 0) { stem = name; ext = ""; }
        var start = 2;
        if (Numbered().Match(stem) is { Success: true } m && int.TryParse(m.Groups[2].Value, out var n))
        {
            stem = m.Groups[1].Value;
            start = n + 1;
        }
        for (var i = start; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!used.Contains(candidate)) return candidate;
        }
    }

    private static readonly string[] Compound = [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst"];

    /// <summary>".xlsx"; ".tar.gz" counts as one extension so "a.tar.gz" becomes "a (2).tar.gz".</summary>
    private static string ExtensionOf(string name)
        => Compound.FirstOrDefault(c => name.EndsWith(c, StringComparison.OrdinalIgnoreCase) && name.Length > c.Length) ?? Path.GetExtension(name);

    [GeneratedRegex(@"^(.*) \((\d{1,6})\)$")]
    private static partial Regex Numbered();
}
