namespace IPop.Core.Entities;

/// Preferensi notifikasi per pengguna (Fase 4): jam senyap + jenis yang dibisukan.
/// Disimpan server-side agar berlaku lintas perangkat; toast/banner menghormatinya.
public class NotificationPreference
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    /// Jam senyap aktif.
    public bool QuietHoursEnabled { get; set; }
    /// Mulai jam senyap (HH:mm, waktu lokal pengguna).
    public string? QuietStart { get; set; }
    /// Selesai jam senyap (HH:mm).
    public string? QuietEnd { get; set; }

    /// Hari aktif jam senyap, dipisah koma (mis. "mon,tue,wed"). Kosong = semua hari.
    public string QuietDays { get; set; } = "";

    /// Izinkan notifikasi penting (high priority) tetap masuk saat jam senyap.
    public bool AllowImportant { get; set; } = true;

    /// Jenis notifikasi yang dibisukan, dipisah koma (mis. "chat,news"). Kosong = semua tampil.
    public string MutedTypes { get; set; } = "";

    /// Windows toasts (Web Push) show the chat message text; off = "Pesan baru" only.
    public bool PushShowPreview { get; set; } = true;

    /// Pop-ups only for what matters. Null = the default for this person.
    public bool? ImportantOnly { get; set; }
    /// Pop-ups say who and which app, not what. Null = the opposite of PushShowPreview.
    public bool? HideContent { get; set; }
    /// Tag filter last used, comma separated ("urgent,sign").
    public string? TagFilter { get; set; }
    /// When the last 08:00/13:00 summary went out: the next one counts from here, and only one server sends each.
    public DateTime? LastDigestAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public User User { get; set; } = default!;
}
