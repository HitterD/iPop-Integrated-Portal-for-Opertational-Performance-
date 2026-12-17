namespace IPop.Web.Models;

/// Who has a profile photo, as user id → photo URL (item 230 step B). Loaded once by the shell from
/// /api/photos?by=id and reloaded on directoryChanged, so no list DTO has to carry photo fields. One
/// signed-in user per browser tab, so a static cache is safe here.
///
/// Compat (remove in step C, once no caller looks a photo up by NIK): a lookup by a key that is not a
/// user id (a NIK) asks <see cref="LegacyLoader"/> once for the old NIK-keyed map. The NIK map is only
/// fetched when such a caller actually renders, so it stops being downloaded by itself once every
/// module passes user ids.
public static class AvatarPhotos
{
    private static Dictionary<string, string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _legacy = new(StringComparer.OrdinalIgnoreCase);
    private static bool _legacyRequested;

    public static event Action? Changed;

    /// Bumped on every Set/Clear. A component that skips re-rendering while its own inputs are unchanged
    /// (chat rows) puts this in its change check, so a photo map that arrives late still redraws it.
    public static int Version { get; private set; }

    private static Uri? _base;

    /// Loads the legacy NIK-keyed map (AuthState registers GET /api/photos). Null in tests.
    public static Func<Task>? LegacyLoader { get; set; }

    /// True once a NIK lookup asked for the legacy map (AuthState then reloads it with the id map).
    public static bool LegacyWanted => _legacyRequested;

    /// The user-id keyed map (key → photo id) from /api/photos?by=id.
    public static void Set(Uri apiBase, IReadOnlyDictionary<string, string>? photoIds)
    {
        _base = apiBase;
        _ids = Copy(photoIds);
        Bump();
    }

    /// The legacy map (NIK and user id → photo id) from /api/photos.
    public static void SetLegacy(Uri apiBase, IReadOnlyDictionary<string, string>? photoIds)
    {
        _base = apiBase;
        _legacy = Copy(photoIds);
        _legacyRequested = true;
        Bump();
    }

    public static void Clear()
    {
        _ids = new(StringComparer.OrdinalIgnoreCase);
        _legacy = new(StringComparer.OrdinalIgnoreCase);
        _legacyRequested = false;
        Bump();
    }

    /// The 256px photo URL for a user id or (compat) a NIK; null when the person has no photo.
    public static string? Url(string? key) => PhotoId(key) is { } id ? Build(id, large: false) : null;

    public static string? Url(Guid? userId) => userId is { } id ? Url(Key(id)) : null;

    /// Up-to-1024px copy by photo id (the API falls back to the 256px avatar).
    public static string? LargeById(string? photoId) => ById(photoId) is { } url ? url + "/large" : null;

    /// Up-to-1024px copy for the photo viewer (the API falls back to the 256px avatar).
    public static string? LargeUrl(string? key) => PhotoId(key) is { } id ? Build(id, large: true) : null;

    public static string? LargeUrl(Guid? userId) => userId is { } id ? LargeUrl(Key(id)) : null;

    /// The photo URL for a payload that carries a photo id instead of a person key (People search, Frequently contacted).
    public static string? ById(string? photoId) => string.IsNullOrEmpty(photoId) ? null : Build(photoId, large: false);

    /// The one string form of a user id used as a cache and palette key.
    public static string Key(Guid userId) => userId.ToString("D");

    /// Inline style for an initials avatar: the palette colour, plus the photo on top when there
    /// is one. The initials stay in the DOM (screen readers, fallback) but turn transparent.
    public static string Style(string? key)
    {
        var color = AvatarPalette.For(key);
        return Url(key) is { } url
            ? $"background:{color} url('{url}') center/cover no-repeat;color:transparent"
            : $"background:{color}";
    }

    public static string Style(Guid? userId) => Style(userId is { } id ? Key(id) : null);

    public static string Initials(string? name)
    {
        var letters = string.Concat((name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => char.IsLetterOrDigit(w[0])).Select(w => w[0]).Take(2)).ToUpperInvariant();
        return letters.Length > 0 ? letters : "?";
    }

    private static string? PhotoId(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (_ids.TryGetValue(key, out var id) || _legacy.TryGetValue(key, out id)) return id;
        if (!Guid.TryParse(key, out _)) RequestLegacy();
        return null;
    }

    private static void RequestLegacy()
    {
        if (_legacyRequested || LegacyLoader is not { } load) return;
        _legacyRequested = true;
        _ = Run(load);

        static async Task Run(Func<Task> load)
        {
            try { await load(); } catch { /* the next directoryChanged reload tries again */ }
        }
    }

    private static string Build(string photoId, bool large)
    {
        var path = $"/api/photos/{Uri.EscapeDataString(photoId)}{(large ? "/large" : "")}";
        return _base is null ? path : new Uri(_base, path).ToString();
    }

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string>? map) =>
        map?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);

    private static void Bump() { Version++; Changed?.Invoke(); }
}
