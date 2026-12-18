using System.Text.Json;
using Microsoft.JSInterop;

namespace IPop.Web.Services;

/// Server-backed favorites with an account-specific offline cache, keyed by user id (item 230 step B):
/// GET /api/directory/favorites?by=id, PUT/DELETE /api/directory/favorites/{userId}, localStorage v2 (ids only).
///
/// Migration: the v1 cache (NIKs, keyed by the account's NIK) still answers NIK lookups offline until the
/// first server read; that read returns every favorite as a user id (the server converts its NIK rows), is
/// written as v2 and v1 is removed. Nothing is lost: a v1 entry the server no longer has was unfavorited.
///
/// Compat (marked [Obsolete] in step D, item 261; remove in step E): IsFavorite/ToggleAsync(string) still take a NIK from call-sites not moved yet. The
/// NIK list (GET /api/directory/favorites) is then fetched once, in memory only, never cached in v2.
public sealed class FavoriteContacts(IJSRuntime js, AuthState auth)
{
    private HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> niks = new(StringComparer.OrdinalIgnoreCase);
    private string? account;
    private Task? loading;
    private Task? loadingNiks;
    public event Action? Changed;

    private string? CurrentAccount => auth.Me?.UserId is { } id ? id.ToString("D") : null;
    internal static string KeyV2(string userId) => $"ipop.directory.favorites.v2.{Uri.EscapeDataString(userId)}";
    internal static string KeyV1(string nik) => $"ipop.directory.favorites.v1.{Uri.EscapeDataString(nik)}";

    private void SyncAccount()
    {
        if (account == CurrentAccount) return;
        account = CurrentAccount;
        ids = new(StringComparer.OrdinalIgnoreCase); niks = new(StringComparer.OrdinalIgnoreCase);
        loading = null; loadingNiks = null;
    }

    /// The favorite contacts' user ids ("D" format).
    public IReadOnlySet<string> All { get { SyncAccount(); return ids; } }

    public bool IsFavorite(Guid userId) { SyncAccount(); return ids.Contains(userId.ToString("D")); }

    /// A user id ("D" format) or, compat, a NIK.
    [Obsolete(NikCompat.Plan)]
    public bool IsFavorite(string key)
    {
        if (Guid.TryParse(key, out var id)) return IsFavorite(id);
        SyncAccount();
        if (account is not null) loadingNiks ??= LoadNiksAsync(account);
        return niks.Contains(key);
    }

    public Task EnsureLoadedAsync()
    {
        SyncAccount();
        return account is null ? Task.CompletedTask : loading ??= LoadAsync(account);
    }

    private async Task LoadAsync(string owner)
    {
        var ownNik = auth.Me?.Nik;
        try
        {
            if (await ReadAsync(KeyV2(owner)) is { } cached && owner == CurrentAccount) ids = SplitIds(cached).Ids;
            // v1 (NIKs) answers NIK lookups offline until the server has given us ids.
            if (ownNik is not null && await ReadAsync(KeyV1(ownNik)) is { } legacy && owner == CurrentAccount && niks.Count == 0) niks = legacy;
        }
        catch { }
        try
        {
            var server = await auth.GetAsync<string[]>("/api/directory/favorites?by=id");
            if (owner != CurrentAccount || server is null) return;
            var (valid, notIds) = SplitIds(server);
            if (notIds.Count > 0)
            {
                // An older server ignores ?by=id and answers NIKs: keep them as the NIK set (memory only), never
                // store them as ids, and keep v1 for the next load.
                foreach (var id in valid) ids.Add(id);
                if (niks.Count == 0) niks = notIds;
                return;
            }
            ids = valid;
            await Persist(owner);
            if (ownNik is not null) try { await js.InvokeVoidAsync("localStorage.removeItem", KeyV1(ownNik)); } catch { }
        }
        catch { }
    }

    /// Server entries that parse as a user id ("D" format) versus anything else (a NIK from an older server).
    internal static (HashSet<string> Ids, HashSet<string> Other) SplitIds(IEnumerable<string?> values)
    {
        var good = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var other = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in values)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (Guid.TryParse(v, out var id)) good.Add(id.ToString("D")); else other.Add(v.Trim());
        }
        return (good, other);
    }

    private async Task LoadNiksAsync(string owner)
    {
        try
        {
            var server = await auth.GetAsync<string[]>("/api/directory/favorites");
            if (owner != CurrentAccount || server is null) return;
            niks = server.ToHashSet(StringComparer.OrdinalIgnoreCase);
            Changed?.Invoke();
        }
        catch { loadingNiks = null; }
    }

    public Task<bool> ToggleAsync(Guid userId) => ToggleKeyAsync(userId.ToString("D"));

    /// Toggles by user id or, compat, NIK; true when the contact is a favorite afterwards.
    [Obsolete(NikCompat.Plan)]
    public Task<bool> ToggleAsync(string key) => ToggleKeyAsync(key);

    private async Task<bool> ToggleKeyAsync(string key)
    {
        await EnsureLoadedAsync();
        SyncAccount();
        var owner = account;
        if (owner is null) return false;
        var byId = Guid.TryParse(key, out var parsed);
        if (!byId) await (loadingNiks ??= LoadNiksAsync(owner));
        var set = byId ? ids : niks;
        var item = byId ? parsed.ToString("D") : key;
        var nowFav = !set.Contains(item);
        if (nowFav) set.Add(item); else set.Remove(item);
        if (byId) await Persist(owner);
        try
        {
            using var response = await auth.SendAsync(nowFav ? HttpMethod.Put : HttpMethod.Delete, $"/api/directory/favorites/{Uri.EscapeDataString(item)}");
            if (owner == CurrentAccount)
            {
                if (!response.IsSuccessStatusCode)
                {
                    if (nowFav) set.Remove(item); else set.Add(item);
                }
                else if (!byId && await ReadUserIdAsync(response) is { } id)
                {
                    // Keep the id set in step with a NIK toggle.
                    if (nowFav) ids.Add(id); else ids.Remove(id);
                }
                await Persist(owner);
            }
        }
        catch { }
        // Notify after server mutation so server-filtered employee requests see the new state.
        if (owner == CurrentAccount) Changed?.Invoke();
        return owner == CurrentAccount && set.Contains(item);
    }

    private static async Task<string?> ReadUserIdAsync(HttpResponseMessage response)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("userId", out var v) && v.ValueKind == JsonValueKind.String
                && Guid.TryParse(v.GetString(), out var id) ? id.ToString("D") : null;
        }
        catch { return null; }
    }

    private async Task<HashSet<string>?> ReadAsync(string key)
    {
        var raw = await js.InvokeAsync<string?>("localStorage.getItem", key);
        return string.IsNullOrWhiteSpace(raw) ? null
            : (JsonSerializer.Deserialize<string[]>(raw) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task Persist(string owner)
    {
        if (owner != CurrentAccount) return;
        var raw = JsonSerializer.Serialize(ids.ToArray());
        try { await js.InvokeVoidAsync("localStorage.setItem", KeyV2(owner), raw); } catch { }
    }
}
