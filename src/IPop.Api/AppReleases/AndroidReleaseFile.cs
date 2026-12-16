using System.Text.Json;

namespace IPop.Api.AppReleases;

/// One signed release manifest, exactly as the operator wrote it: <see cref="Payload"/> is the canonical JSON
/// string the signature covers and <see cref="Sig"/> the signature. The server never re-serializes either:
/// it holds no signing key, so a changed byte would only break the check in the app.
public sealed class SignedManifest
{
    private readonly JsonElement fields;

    public SignedManifest(string payload, string sig)
    {
        Payload = payload;
        Sig = sig;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            fields = doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : default;
        }
        catch (JsonException) { fields = default; }
    }

    public string Payload { get; }
    public string Sig { get; }

    /// Fields the server may READ from the payload (channel decisions, admin status). Never written back.
    public int VersionCode => Int("versionCode");
    public int MinSupported => Int("minSupported");
    public long SizeBytes => fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("sizeBytes", out var e) && e.TryGetInt64(out var v) ? v : 0;
    public string? VersionName => Text("versionName");
    public string? SignedAt => Text("signedAt");
    public string? ExpiresAt => Text("expiresAt");
    public bool Mandatory => fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("mandatory", out var e) && e.ValueKind == JsonValueKind.True;

    private int Int(string name) => fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var e) && e.TryGetInt32(out var v) ? v : 0;
    private string? Text(string name) => fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
}

/// /data/android/release.json: <c>{"stable":{"payload":"...","sig":"..."},"pilot":{...}|null}</c>, written by the operator
/// (publish tooling). Unreadable, incomplete or version-less files are "no release" (callers answer 404, no details).
public sealed record AndroidReleaseState(SignedManifest Stable, SignedManifest? Pilot)
{
    public const string DefaultPath = "C:/ipop-ops/android/release.json";

    public static string PathOf(IConfiguration cfg) => cfg["AndroidApp:ReleasePath"] ?? DefaultPath;

    public static AndroidReleaseState? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var stable = ManifestOf(doc.RootElement, "stable");
            if (stable is null) return null;
            return new AndroidReleaseState(stable, ManifestOf(doc.RootElement, "pilot"));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// Pilot only when it is newer than stable (a stale pilot entry never downgrades anyone).
    public SignedManifest For(bool isPilot) => isPilot && Pilot is not null && Pilot.VersionCode > Stable.VersionCode ? Pilot : Stable;

    private static SignedManifest? ManifestOf(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.String
            || !e.TryGetProperty("sig", out var s) || s.ValueKind != JsonValueKind.String) return null;
        var m = new SignedManifest(p.GetString()!, s.GetString()!);
        return m.Sig.Length > 0 && m.VersionCode > 0 ? m : null;
    }
}
