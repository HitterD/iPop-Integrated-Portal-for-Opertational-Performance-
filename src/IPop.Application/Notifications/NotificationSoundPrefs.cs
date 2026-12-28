using System.Text.Json;

namespace IPop.Application.Notifications;

/// A person's notification sounds, saved on their account (ui-prefs "sounds") so the web app and the Notifier on every
/// PC play the same pick (BIGIS 71). Same shape as the web's old localStorage "notification-sounds":
/// <c>{"volume":0-100,"map":{"mail":"x-glass","notes":""}}</c> where <c>map</c> holds only modules that differ from
/// their default sound ("" = no sound). The Notifier keeps its own volume (Settings) and reads only the map.
public sealed record NotificationSoundPrefs(int Volume, IReadOnlyDictionary<string, string> Map)
{
    public const int DefaultVolume = 80;
    /// What the web's picker and js/sounds.js call a module: the notification kinds that have a sound of their own.
    public static readonly string[] Modules = ["dm", "group", "mention", "mail", "meeting", "project", "announce", "notes", "tickets", "system"];
    /// Sounds a person may pick (wwwroot/sounds and the Notifier's Assets). A module's default is the file with its own name.
    public static readonly string[] Choices =
        ["dm", "group", "mention", "mail", "meeting", "meeting-urgent", "project", "announce", "announce-firm", "notes", "tickets", "system", "x-glass", "x-drop", "x-harp"];
    /// Same melody, louder: only while the module keeps its default (a sound the person picked plays as picked).
    private static readonly Dictionary<string, string> Urgent = new() { ["meeting"] = "meeting-urgent", ["announce"] = "announce-firm" };

    public static NotificationSoundPrefs Default { get; } = new(DefaultVolume, new Dictionary<string, string>());

    /// Normalised: unknown modules/files and picks equal to the default are dropped, volume clamped. Anything unreadable = defaults.
    public static NotificationSoundPrefs Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Default;
            var volume = root.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
                ? (int)Math.Clamp(Math.Round(d), 0, 100) : DefaultVolume;
            var map = new Dictionary<string, string>();
            if (root.TryGetProperty("map", out var m) && m.ValueKind == JsonValueKind.Object)
                foreach (var p in m.EnumerateObject())
                    if (Array.IndexOf(Modules, p.Name) >= 0 && p.Value.ValueKind == JsonValueKind.String
                        && p.Value.GetString() is { } file && (file == "" || Array.IndexOf(Choices, file) >= 0) && file != p.Name)
                        map[p.Name] = file;
            return new NotificationSoundPrefs(volume, map);
        }
        catch (JsonException) { return Default; }
    }

    public string ToJson() => JsonSerializer.Serialize(new { volume = Volume, map = Map });

    /// True when nothing differs from the defaults (nothing worth saving).
    public bool IsDefault => Volume == DefaultVolume && Map.Count == 0;

    /// The sound file to play for a module; null = the person chose "No sound".
    public string? FileFor(string module, bool urgent)
    {
        if (Array.IndexOf(Modules, module) < 0) module = "system";
        var name = Map.TryGetValue(module, out var picked) ? picked : module;
        if (name == "") return null;
        return urgent && name == module && Urgent.TryGetValue(module, out var loud) ? loud : name;
    }

    /// The module (and whether it is the louder variant) for a notification as the Notifier sees it.
    public static (string Module, bool Urgent) ModuleFor(string module, string? eventType) => module switch
    {
        "mail" => ("mail", false),
        "tickets" => ("tickets", false),
        "calendar" => ("meeting", eventType == "meeting.reminder"),
        "chat" => (eventType == "chat.mention" ? "mention" : "dm", false),
        "projects" => ("project", false),
        "news" => ("announce", eventType is "memo.mandatory" or "news.condolence"),
        "notes" => ("notes", false),
        _ => ("system", false),
    };
}
