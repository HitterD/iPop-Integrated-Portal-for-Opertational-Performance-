using System.Net.Http.Json;

namespace IPop.Web.Services;

/// Fills in department, site and email for recipients the composer holds by name only (a draft, a reply, a
/// forward). One small Directory call for all of them; the answer never carries position or NIK-only data
/// beyond the NIK the rows already have.
public static class MailRecipientLookup
{
    /// A row that still needs a lookup: it has a person but no department yet.
    public static bool NeedsLookup(MemberSearchRow r) => string.IsNullOrEmpty(r.Department) && string.IsNullOrEmpty(r.Site);

    /// Returns the rows with details merged in. On any failure the rows come back as they were: the chip just
    /// keeps showing the name.
    public static async Task<List<MemberSearchRow>> FillAsync(AuthState auth, IReadOnlyList<MemberSearchRow> rows, CancellationToken ct = default)
    {
        var need = rows.Where(NeedsLookup).Select(r => r.Nik).Distinct().Take(200).ToArray();
        if (need.Length == 0) return rows.ToList();
        try
        {
            using var resp = await auth.SendAsync(HttpMethod.Post, "/api/directory/member-lookup", new { niks = need }, ct);
            if (!resp.IsSuccessStatusCode) return rows.ToList();
            var found = await resp.Content.ReadFromJsonAsync<MemberSearchRow[]>(cancellationToken: ct) ?? [];
            var byNik = found.ToDictionary(f => f.Nik, StringComparer.OrdinalIgnoreCase);
            return rows.Select(r => byNik.TryGetValue(r.Nik, out var f)
                ? r with { Department = f.Department ?? r.Department, Site = f.Site, Email = f.Email, UserId = f.UserId ?? r.UserId }
                : r).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return rows.ToList();
        }
    }
}
