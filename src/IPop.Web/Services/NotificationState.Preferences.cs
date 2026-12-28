using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using IPop.Application.Notifications;
using IPop.Application.Realtime;

namespace IPop.Web.Services;

/// Quiet hours, muted types and the local on/off switches (what may show at all).
public partial class NotificationState
{
    // ── Preferensi notifikasi (Fase 4) — jam senyap + jenis dibisukan. ──
    // Dimuat dari server; menghormati jam senyap (rentang lintas tengah malam didukung),
    // hari aktif (QuietDays), pengecualian prioritas tinggi (AllowImportant),
    // dan daftar jenis yang dibisukan. Gagal memuat = tidak menekan apa pun.
    private NotificationPrefs _prefs = NotificationPrefs.Empty;

    public async Task LoadPreferencesAsync()
    {
        try
        {
            var p = await _auth.GetAsync<NotificationPrefsDto>("/api/notifications/v1/preferences");
            if (p is not null) _prefs = NotificationPrefs.From(p);
        }
        catch { /* preferensi opsional — lanjut tanpa penekanan */ }

        // Local-only prefs (EnableNotifications, ShowBadge, PlaySound, ShowPreview) live in localStorage.
        if (_js is not null)
        {
            try
            {
                var json = await _auth.GetUserSettingAsync("notification-preferences");
                if (!string.IsNullOrEmpty(json))
                {
                    var local = System.Text.Json.JsonSerializer.Deserialize<LocalNotifPrefs>(json);
                    if (local is not null)
                        _prefs = _prefs with
                        {
                            EnableNotifications = local.EnableNotifications,
                            ShowBadge = local.ShowBadge,
                            ShowPreview = local.ShowPreview,
                            PlaySound = local.PlaySound
                        };
                }
            }
            catch { /* localStorage tidak tersedia — pakai default server */ }
        }

        // Notifikasi dinonaktifkan → bersihkan banner & chat popup yang sedang tampil agar tidak
        // tersisa di layar sampai timer-nya habis.
        if (!_prefs.EnableNotifications)
        {
            if (_activeBanners.Count > 0)
            {
                foreach (var b in _activeBanners.ToList())
                {
                    try { b.Cts.Cancel(); b.Cts.Dispose(); } catch { }
                }
                _activeBanners.Clear();
                BannersChanged?.Invoke();
            }
            DismissAllChatPopups();
        }

        PreferencesChanged?.Invoke();
    }

    /// Prefs efektif saat ini (untuk MainLayout/ToastHost membaca ShowBadge dsb. tanpa menunggu reload).
    public bool CurrentShowBadge => _prefs.ShowBadge;
    public bool CurrentEnableNotifications => _prefs.EnableNotifications;
    public bool CurrentShowPreview => _prefs.ShowPreview;
    public bool CurrentPlaySound => _prefs.PlaySound;

    internal bool ShouldSuppress(string eventType, string? targetUrl = null, string? priority = null)
    {
        if (!_prefs.EnableNotifications) return true; // notifikasi dinonaktifkan sepenuhnya
        if (NotificationCategory.IsMuted(_prefs.MutedTypes, eventType, targetUrl, ClassifyEventType(eventType))) return true;
        return IsInQuietHours(_prefs, priority);
    }

    /// <summary>
    /// Evaluasi jam senyap di sisi klien, konsisten dengan backend:
    /// zona waktu efektif dari server (profil ?? "SE Asia Standard Time"), QuietDays,
    /// rentang lintas tengah malam, dan pengecualian AllowImportant untuk prioritas "high".
    /// Bila ID zona tidak dikenali runtime ini, jam senyap TIDAK diterapkan di klien
    /// (fail-open) — backend tetap menjadi penekan otoritatif, sehingga keduanya tidak
    /// pernah berbeda arah (klien menekan sementara server tidak).
    /// </summary>
    internal static bool IsInQuietHours(NotificationPrefs prefs, string? priority = null)
        => IsInQuietHoursAt(prefs, DateTime.UtcNow, priority);

    /// Varian dengan waktu yang dapat diinjeksikan — membuat pengujian deterministik
    /// (tidak bergantung pada jam/zona mesin pengujian).
    internal static bool IsInQuietHoursAt(NotificationPrefs prefs, DateTime utcNow, string? priority = null)
    {
        if (!prefs.QuietHoursEnabled || prefs.QuietStart is not { } qs || prefs.QuietEnd is not { } qe)
            return false;

        DateTime now;
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(prefs.TimeZoneId ?? "SE Asia Standard Time");
            now = TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz);
        }
        catch { return false; } // fail-open: biarkan backend yang menekan
        var current = TimeOnly.FromDateTime(now);

        // QuietDays: bila diisi, jam senyap hanya berlaku pada hari-hari tersebut.
        if (prefs.QuietDays.Count > 0)
        {
            var todayShort = now.DayOfWeek.ToString().ToLowerInvariant()[..3]; // "mon".."sun"
            if (!prefs.QuietDays.Contains(todayShort)) return false;
        }

        // Rentang lintas tengah malam (22:00–06:00) vs rentang normal (13:00–17:00).
        var inQuiet = qs <= qe
            ? current >= qs && current < qe
            : current >= qs || current < qe;
        // AllowImportant=true → notifikasi high priority tetap tampil walau jam senyap.
        return inQuiet && !(prefs.AllowImportant && string.Equals(priority, "high", StringComparison.OrdinalIgnoreCase));
    }

    private sealed record LocalNotifPrefs(bool EnableNotifications = true, bool ShowBadge = true, bool ShowPreview = true, bool PlaySound = true);
    internal sealed record NotificationPrefsDto(bool QuietHoursEnabled, string? QuietStart, string? QuietEnd, string? MutedTypes, string? QuietDays = null, bool AllowImportant = true, string? TimeZoneId = null);
    internal sealed record NotificationPrefs(
        bool QuietHoursEnabled, TimeOnly? QuietStart, TimeOnly? QuietEnd,
        HashSet<string> MutedTypes, HashSet<string> QuietDays,
        bool EnableNotifications, bool AllowImportant, bool ShowBadge, bool ShowPreview, bool PlaySound,
        string? TimeZoneId)
    {
        public static readonly NotificationPrefs Empty = new(false, null, null, [], [], true, true, true, true, true, null);
        public static NotificationPrefs From(NotificationPrefsDto d) => new(
            d.QuietHoursEnabled,
            TimeOnly.TryParse(d.QuietStart, out var qs) ? qs : null,
            TimeOnly.TryParse(d.QuietEnd, out var qe) ? qe : null,
            (d.MutedTypes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase),
            (d.QuietDays ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase),
            true,
            d.AllowImportant,
            true,
            true,
            true,
            d.TimeZoneId);
    }
}
