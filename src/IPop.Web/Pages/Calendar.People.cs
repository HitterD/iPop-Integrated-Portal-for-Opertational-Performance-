// People in the Calendar are keyed by user id: NIK and position are admin-only (office rule 2026-12-17), so the page
// never needs a NIK to name, invite, follow or link to someone. Rows from pickers that still carry a NIK keep working.
using IPop.Web.Services;

namespace IPop.Web.Pages;

public partial class Calendar
{
    /// The user id of a picked person: the row's UserId, or a Guid key (invite picker, links); null for a NIK-only row.
    internal static Guid? IdOf(MemberSearchRow r) => r.UserId ?? (Guid.TryParse(r.Nik, out var g) ? g : null);

    /// The key a row is compared and sent by: the user id ("D"), else the legacy NIK.
    internal static string KeyOf(MemberSearchRow r) => IdOf(r)?.ToString("D") ?? r.Nik;

    /// A person known by user id only (the client holds no NIK for them).
    internal static MemberSearchRow RowFor(Guid userId, string name, string? department = null) => new("", name, null, department, userId);

    /// An invite-picker person (Key = user id; a NIK from an old handoff still works).
    internal static MemberSearchRow RowFor(InvitePersonDto p) =>
        Guid.TryParse(p.Key, out var id) ? RowFor(id, p.Name, p.Department) : new(p.Key, p.Name, null, p.Department);

    internal bool IsMe(MemberSearchRow r) => IdOf(r) is { } id ? id == Auth.Me?.UserId : r.Nik == Auth.Me?.Nik;

    /// A person from a link or a handoff (user id, or a NIK from an old link): resolved to a user id and a name.
    internal async Task<MemberSearchRow> PersonRowAsync(string key)
    {
        try
        {
            if (await Auth.GetAsync<DirectoryEmployeeDto>($"/api/chat/users/{Uri.EscapeDataString(key)}") is { } d)
                return d.UserId is { } id ? RowFor(id, d.Name, d.Department) : new(key, d.Name, null, d.Department);
        }
        catch { }
        return Guid.TryParse(key, out var g) ? RowFor(g, "Unknown person") : new(key, "Unknown person", null, null);
    }
}
