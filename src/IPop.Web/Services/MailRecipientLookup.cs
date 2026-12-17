using System.Net.Http.Json;

namespace IPop.Web.Services;

/// Fills in department, site, email and photo for recipients the composer holds by name only (a draft, a reply, a
/// forward). One small Directory call for all of them, asked by user id (a bare NIK only for rows that have no id yet);
/// the answer never carries position for a normal user.
public static class MailRecipientLookup
{
    /// A row that still needs a lookup: it has a person but no department / photo yet.
    public static bool NeedsLookup(MemberSearchRow r) => string.IsNullOrEmpty(r.Department) && string.IsNullOrEmpty(r.Site);

    /// Returns the rows with details merged in. On any failure the rows come back as they were: the chip just
    /// keeps showing the name.
    public static async Task<List<MemberSearchRow>> FillAsync(AuthState auth, IReadOnlyList<MemberSearchRow> rows, CancellationToken ct = default)
    {
        var need = rows.Where(NeedsLookup).ToList();
        if (need.Count == 0) return rows.ToList();
        var userIds = need.Where(r => r.UserId.HasValue).Select(r => r.UserId!.Value).Distinct().Take(200).ToArray();
        var niks = need.Where(r => !r.UserId.HasValue).Select(r => r.Nik).Distinct().Take(200 - userIds.Length).ToArray();
        try
        {
            using var resp = await auth.SendAsync(HttpMethod.Post, "/api/directory/member-lookup", new { userIds, niks }, ct);
            if (!resp.IsSuccessStatusCode) return rows.ToList();
            var found = await resp.Content.ReadFromJsonAsync<MemberSearchRow[]>(cancellationToken: ct) ?? [];
            return rows.Select(r => found.FirstOrDefault(f => MailRecipientKey.Same(f, r)) is { } f
                ? r with { Department = f.Department ?? r.Department, Site = f.Site, Email = f.Email, PhotoId = f.PhotoId, UserId = f.UserId ?? r.UserId }
                : r).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return rows.ToList();
        }
    }
}
