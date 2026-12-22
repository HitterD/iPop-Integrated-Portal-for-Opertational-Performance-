using IPop.Application;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Infrastructure.Search;

/// Active accounts that are not a person (DirectoryAccounts), read from the names only; nothing is changed. Every
/// Directory request needs the list, so with a cache it is kept for a few seconds instead of re-reading all names.
public static class HiddenAccounts
{
    private const string Key = "directory.hidden-accounts";
    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(30);

    public static async Task<List<Guid>> IdsAsync(IPopDbContext db, CancellationToken ct, IMemoryCache? cache = null)
    {
        if (cache is not null && cache.TryGetValue(Key, out List<Guid>? kept) && kept is not null) return kept;
        var ids = (await db.Users.AsNoTracking().Where(u => u.IsActive).Select(u => new { u.Id, u.Name }).ToListAsync(ct))
            .Where(u => !DirectoryAccounts.IsPerson(u.Name)).Select(u => u.Id).ToList();
        cache?.Set(Key, ids, Keep);
        return ids;
    }
}
