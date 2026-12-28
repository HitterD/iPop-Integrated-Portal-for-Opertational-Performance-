using System.Collections.Concurrent;
using IPop.Application.Approval;
using IPop.Application.Notifier;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Notifications;

/// A leader of the signed-in person for the Notifier's priority inbox. Reason = why ("Manager", "General Manager",
/// "BOD / GM level"). Never NIK or position (office rule).
public record NotifierLeader(Guid Id, string Name, string? Department, string Reason);
public record NotifierPerson(Guid Id, string Name, string? Department);
public record NotifierLeaders(IReadOnlyList<NotifierLeader> Leaders, IReadOnlyList<NotifierPerson> Vips);

/// My leaders and VIPs: the Notifier shows them as Needs action, and Important only lets their mail and direct chat through.
/// Moved from NotifierEndpoints unchanged.
public static class NotificationLeaders
{
    private static readonly TimeSpan LeadersTtl = TimeSpan.FromMinutes(10);
    /// Per person: their leaders, with the chain version they were built from. Bounded (oldest half dropped beyond
    /// <see cref="MaxCachedPeople"/>); a chain write (ApproverChainVersion) invalidates every entry at once.
    private static readonly ConcurrentDictionary<Guid, (DateTime At, long Version, IReadOnlyList<NotifierLeader> Leaders)> LeadersCache = new();
    private const int MaxCachedPeople = 5000;
    /// The BOD / GM level is the same for everyone: computed once per <see cref="LeadersTtl"/> (or chain change).
    private static (DateTime At, long Version, IReadOnlyCollection<string> Niks)? topLevel;
    private static readonly SemaphoreSlim TopGate = new(1, 1);
    public const string TopLevelReason = "BOD / GM level";
    private static readonly string[] TopLevels = ["GENERAL MANAGER", "DIRECTOR"];

    /// My leaders: everyone in my own approver chain (reason = the slot's label), every GM/Director (by the HC
    /// workbook's level) and everyone sitting in slot 8 (GM) or 9 (Director) of any chain ("BOD / GM level"), minus
    /// me. Leaders are cached 10 minutes per person; VIPs are read fresh from my Notifier settings.
    public static async Task<NotifierLeaders> LeadersAsync(IPopDbContext db, Guid userId, DateTime now, CancellationToken ct)
    {
        IReadOnlyList<NotifierLeader> leaders;
        var version = ApproverChainVersion.Current;
        if (LeadersCache.TryGetValue(userId, out var hit) && now - hit.At < LeadersTtl && hit.Version == version) leaders = hit.Leaders;
        else
        {
            leaders = await ComputeLeadersAsync(db, userId, await TopLevelNiksAsync(db, now, ct), ct);
            if (LeadersCache.Count >= MaxCachedPeople) TrimCache();
            LeadersCache[userId] = (now, version, leaders);
        }

        var prefs = await db.UserUiPrefs.AsNoTracking().Where(p => p.UserId == userId && p.Key == "notifier").Select(p => p.Json).FirstOrDefaultAsync(ct);
        var vipIds = NotifierSettings.Parse(prefs).Vips;
        var found = vipIds.Count == 0 ? [] : await db.Users.AsNoTracking().Where(u => vipIds.Contains(u.Id) && u.IsActive)
            .Select(u => new NotifierPerson(u.Id, u.Name, u.Department != null ? u.Department.Name : null)).ToListAsync(ct);
        var byId = found.ToDictionary(v => v.Id);
        var vips = vipIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();   // in the order the person added them
        return new NotifierLeaders(leaders, vips);
    }

    /// Drops the cached leaders (tests; a chain import could call it too).
    public static void ForgetLeaders(Guid? userId = null)
    {
        if (userId is { } id) LeadersCache.TryRemove(id, out _);
        else LeadersCache.Clear();
        topLevel = null;
    }

    private static void TrimCache()
    {
        foreach (var k in LeadersCache.OrderBy(e => e.Value.At).Take(LeadersCache.Count / 2).Select(e => e.Key).ToList())
            LeadersCache.TryRemove(k, out _);
    }

    /// Every GM/Director by the workbook level plus everyone in slot 8 (GM) or 9 (Director) of any chain.
    private static async Task<IReadOnlyCollection<string>> TopLevelNiksAsync(IPopDbContext db, DateTime now, CancellationToken ct)
    {
        var version = ApproverChainVersion.Current;
        // Only the real (PostgreSQL) database is cached, as ApprovalService does: test databases never share it.
        var cacheable = db.Database.IsNpgsql();
        if (cacheable && topLevel is { } t && now - t.At < LeadersTtl && t.Version == version) return t.Niks;
        await TopGate.WaitAsync(ct);
        try
        {
            if (cacheable && topLevel is { } t2 && now - t2.At < LeadersTtl && t2.Version == version) return t2.Niks;
            var top = await db.ApproverChains.AsNoTracking()
                .Where(c => c.SourceLevel != null && TopLevels.Contains(c.SourceLevel.Trim().ToUpper()))
                .Select(c => c.Nik).ToListAsync(ct);
            var slotTop = await db.ApproverChains.AsNoTracking()
                .Where(c => c.Slot8Nik != null || c.Slot9Nik != null)
                .Select(c => new { c.Slot8Nik, c.Slot9Nik }).ToListAsync(ct);
            var niks = top.Concat(slotTop.SelectMany(s => new[] { s.Slot8Nik, s.Slot9Nik })).OfType<string>()
                .Select(n => n.Trim()).Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (cacheable) topLevel = (now, version, niks);
            return niks;
        }
        finally { TopGate.Release(); }
    }

    private static async Task<IReadOnlyList<NotifierLeader>> ComputeLeadersAsync(IPopDbContext db, Guid userId, IReadOnlyCollection<string> topNiks, CancellationToken ct)
    {
        var myNik = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Nik).FirstOrDefaultAsync(ct);
        if (myNik is null) return [];
        var reasonByNik = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mine = await db.ApproverChains.AsNoTracking().FirstOrDefaultAsync(c => c.Nik == myNik, ct);
        if (mine is not null)
        {
            var slots = mine.Slots;
            for (var i = 0; i < ApproverChain.SlotCount; i++)
                if (slots[i] is { Length: > 0 } nik) reasonByNik.TryAdd(nik.Trim(), ApproverSlots.Labels[i]);
        }

        foreach (var nik in topNiks) reasonByNik.TryAdd(nik, TopLevelReason);
        reasonByNik.Remove(myNik);
        if (reasonByNik.Count == 0) return [];

        var niks = reasonByNik.Keys.ToList();
        var users = await db.Users.AsNoTracking().Where(u => niks.Contains(u.Nik) && u.IsActive && u.Id != userId)
            .Select(u => new { u.Id, u.Nik, u.Name, Department = u.Department != null ? u.Department.Name : null }).ToListAsync(ct);
        // My own chain first (slot order), then the GM/BOD level, each by name.
        var order = ApproverSlots.Labels.Select((l, i) => (l, i)).ToDictionary(x => x.l, x => x.i);
        return users
            .Select(u => new NotifierLeader(u.Id, u.Name, u.Department, reasonByNik[u.Nik]))
            .OrderBy(l => order.GetValueOrDefault(l.Reason, int.MaxValue)).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// Is <paramref name="actorId"/> one of this person's leaders or VIPs?
    public static async Task<bool> IsLeaderOrVipAsync(IPopDbContext db, Guid userId, Guid actorId, DateTime now, CancellationToken ct)
    {
        var mine = await LeadersAsync(db, userId, now, ct);
        return mine.Leaders.Any(l => l.Id == actorId) || mine.Vips.Any(v => v.Id == actorId);
    }
}
