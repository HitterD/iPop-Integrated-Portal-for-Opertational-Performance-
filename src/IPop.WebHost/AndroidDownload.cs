using System.Text.RegularExpressions;

namespace IPop.WebHost;

/// GET/HEAD /download/android/{file}: the versioned APKs of the Android self-update (docs/android-release.md).
/// Anonymous on purpose: the app verifies the signed manifest's sha256, size and the APK's signing certificate
/// before it installs anything. Only names like "ipop-12.apk" from one folder; no listing, no other file, no path.
public static partial class AndroidDownload
{
    public const string DefaultDir = "C:/ipop-ops/android";

    [GeneratedRegex(@"^ipop-[0-9]{1,9}\.apk\z", RegexOptions.CultureInvariant)]
    private static partial Regex Allowed();

    public static bool FileAllowed(string? file) => file is not null && Allowed().IsMatch(file);

    public static void Map(WebApplication app)
    {
        app.MapMethods("/download/android/{file}", ["GET", "HEAD"], (string file, HttpContext ctx) =>
        {
            var dir = app.Configuration["AndroidApp:ReleaseDir"] ?? DefaultDir;
            if (string.IsNullOrWhiteSpace(dir) || !FileAllowed(file)) return Results.NotFound();
            var root = Path.GetFullPath(dir);
            var full = Path.GetFullPath(Path.Combine(root, file));
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(full)) return Results.NotFound();
            // Versioned names never change content, but a re-published file must not be served stale.
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.File(full, "application/vnd.android.package-archive", file, enableRangeProcessing: true);
        });
    }
}
