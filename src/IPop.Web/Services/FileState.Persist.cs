using Microsoft.JSInterop;

namespace IPop.Web.Services;

// Listings that survive a page reload (audit item 62, F-2): the last 60 folders per account in IndexedDB, via
// js/files-fast.js. The in-memory cache (3 minutes) still answers first; this one answers when it is empty.
public partial class FileState
{
    internal const string FastModule = "./js/files-fast.js?v=20261217-review";
    /// <summary>IndexedDB name used by files-fast.js; AuthState deletes it on sign-out.</summary>
    public const string ListingDatabase = "ipop-files-cache";
    private IJSObjectReference? _fast;
    private IJSRuntime? _fastJs;

    private async Task<IJSObjectReference?> FastAsync(IJSRuntime js)
    {
        try { _fastJs = js; return _fast ??= await js.InvokeAsync<IJSObjectReference>("import", FastModule); }
        catch { return null; }   // no IndexedDB or module: the page simply loads from the API as before
    }

    /// <summary>What this account saw in this folder last time, or null. Never throws.</summary>
    public async Task<PersistedListing?> LoadPersistedAsync(IJSRuntime js, string server, string path)
    {
        try
        {
            // A reload can reach Files before the shell has read who is signed in; without the account there is no key.
            if ((auth.Me ?? await auth.LoadMeAsync())?.Nik is not { Length: > 0 } nik) return null;
            var fast = await FastAsync(js);
            return fast is null ? null : await fast.InvokeAsync<PersistedListing?>("getListing", nik, server, path);
        }
        catch { return null; }
    }

    /// <summary>Saves a complete listing; failures (quota, private mode) are ignored: the cache only speeds things up.</summary>
    public async Task SavePersistedAsync(IJSRuntime js, string server, string path, IReadOnlyList<SynoItemDto> items)
    {
        if (auth.Me?.Nik is not { Length: > 0 } nik) return;
        try
        {
            var fast = await FastAsync(js);
            if (fast is not null) await fast.InvokeVoidAsync("putListing", nik, server, path, items, Etag(items), items.Count);
        }
        catch { }
    }

    /// <summary>This site's saved listings go (its NAS sign-in changed, so they may belong to another NAS account).</summary>
    public async Task ClearPersistedServerAsync(IJSRuntime js, string server)
    {
        if (auth.Me?.Nik is not { Length: > 0 } nik) return;
        try { if (await FastAsync(js) is { } fast) await fast.InvokeVoidAsync("clearServer", nik, server); }
        catch { }
    }

    /// <summary>Sign-out: nothing stays for the next person on this browser.</summary>
    private void ClearPersistedAll()
    {
        var js = _fastJs;
        if (js is null) return;
        _ = Task.Run(async () => { try { if (await FastAsync(js) is { } fast) await fast.InvokeVoidAsync("clearAll"); } catch { } });
    }

    /// <summary>The listing's identity: entry count, newest modified time and a checksum of names and sizes. Equal etags mean
    /// the page need not redraw. Deterministic across sessions (the string hash code is not, so FNV-1a is used).</summary>
    public static string Etag(IReadOnlyList<SynoItemDto> items)
    {
        long newest = 0;
        ulong h = 14695981039346656037UL;
        foreach (var it in items)
        {
            if (it.Mtime > newest) newest = it.Mtime;
            foreach (var c in it.Name) h = (h ^ c) * 1099511628211UL;
            h = (h ^ (ulong)it.Size) * 1099511628211UL;
            h = (h ^ (it.IsDir ? 1UL : 0UL)) * 1099511628211UL;
        }
        return $"{items.Count}-{newest:x}-{h:x}";
    }
}
