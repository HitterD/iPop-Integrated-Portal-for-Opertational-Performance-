using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using IPop.Application.Files;

namespace IPop.Infrastructure.Files;

/// <summary>A FileStation session and the NAS account it belongs to.</summary>
public readonly record struct NasSession(string Sid, string Account);

/// <summary>
/// Process-wide store of FileStation session ids. <see cref="FileAccessService"/> is scoped (it
/// holds a DbContext), so a cache on the service itself died with every request and each
/// /api/files call logged in to the NAS again — the main cost of opening a folder, and a leaked
/// DSM session per call. Registered as a singleton so a session outlives the request.
/// </summary>
public sealed class SynologySessionCache(TimeProvider? clock = null, TimeSpan? maxLoginJitter = null, NasBrakeOptions? brake = null)
{
    private readonly TimeProvider _time = clock ?? TimeProvider.System;

    /// <summary>Per-NAS brake against DSM Auto Block, shared by user and service-account sign-ins.</summary>
    public NasLoginBrake Brake { get; } = new(clock, brake);

    /// <summary>
    /// Upper bound of the random pause before a stored-credential sign-in that arrives while another one to the
    /// same NAS is under way (BIGIS #55 D). After a pod restart
    /// every session is gone; the pause spreads the re-logins instead of firing them at the NAS together.
    /// Zero by default (tests); the API sets it.
    /// </summary>
    public TimeSpan MaxLoginJitter { get; } = maxLoginJitter ?? TimeSpan.Zero;

    public Task LoginJitterAsync(CancellationToken ct) => MaxLoginJitter <= TimeSpan.Zero
        ? Task.CompletedTask
        : Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * MaxLoginJitter.TotalMilliseconds), _time, ct);

    private readonly ConcurrentDictionary<string, int> _storedSignIns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Counts stored-credential sign-ins under way per NAS. True when another one is already under way: only then
    /// does this one pause, so a rush after a restart is spread and a single sign-in is not slowed down.
    /// </summary>
    public bool BeginStoredSignIn(string server) => _storedSignIns.AddOrUpdate(server, 1, (_, n) => n + 1) > 1;
    public void EndStoredSignIn(string server) => _storedSignIns.AddOrUpdate(server, 0, (_, n) => n - 1);

    private readonly ConcurrentDictionary<(Guid, string), (string Username, string Password, NasSignIn SignIn)> _signInsUnderWay = new();

    /// <summary>A stored or service sign-in that was sent: it goes on when its caller leaves, so the next request can join it.</summary>
    public void RememberSignInUnderWay(Guid? userId, string key, string username, string password, NasSignIn signIn)
    {
        var entry = KeyValuePair.Create((userId ?? Guid.Empty, key), (username, password, signIn));
        _signInsUnderWay[entry.Key] = entry.Value;
        _ = signIn.Sid.ContinueWith(_ => _signInsUnderWay.TryRemove(entry), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Joins the same user's sign-in with the same name and password that the NAS has not answered yet; the caller must
    /// then wait with <see cref="NasSignIn.WaitAsync"/>.
    /// </summary>
    public bool TryJoinSignInUnderWay(Guid? userId, string key, string username, string password, [NotNullWhen(true)] out NasSignIn? signIn)
    {
        signIn = _signInsUnderWay.TryGetValue((userId ?? Guid.Empty, key), out var s)
            && s.Username == username && s.Password == password && s.SignIn.TryJoin() ? s.SignIn : null;
        return signIn is not null;
    }

    /// <summary>
    /// How long a stored password the NAS refused is remembered. The caller marks the stored row, but a caller who left
    /// can't: the next request gets the refusal from here and marks it, without DSM counting the password once more.
    /// </summary>
    public static readonly TimeSpan RefusedFor = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<(Guid, string), (byte[] Login, int Code, DateTimeOffset Until)> _refused = new();
    private readonly byte[] _refusedKey = RandomNumberGenerator.GetBytes(32);

    /// Only a hash with a key of this process, never the password itself.
    private byte[] HashLogin(string username, string password) =>
        HMACSHA256.HashData(_refusedKey, Encoding.UTF8.GetBytes(username + "\0" + password));

    public void RememberRefused(Guid userId, string server, string username, string password, int dsmCode) =>
        _refused[(userId, server)] = (HashLogin(username, password), dsmCode, _time.GetUtcNow() + RefusedFor);

    /// <summary>Did the NAS refuse exactly this name and password lately, and with which DSM code? A changed password is a new one.</summary>
    public bool WasRefused(Guid userId, string server, string username, string password, out int dsmCode)
    {
        var found = _refused.TryGetValue((userId, server), out var r) && r.Until > _time.GetUtcNow()
            && CryptographicOperations.FixedTimeEquals(r.Login, HashLogin(username, password));
        dsmCode = found ? r.Code : 0;
        return found;
    }

    public void ForgetRefused(Guid userId, string server) => _refused.TryRemove((userId, server), out _);

    /// <summary>
    /// How long a user who found no place in the sign-in queue is answered from memory. A page sends several requests
    /// that sign in one after another; without this each would wait the full <see cref="NasLoginBrake.MaxWait"/>.
    /// </summary>
    public static readonly TimeSpan QueueFullFor = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<(Guid, string), DateTimeOffset> _queueFullUntil = new();

    public void RecordQueueFull(Guid userId, string server) => _queueFullUntil[(userId, server)] = _time.GetUtcNow() + QueueFullFor;

    public bool QueueWasFull(Guid userId, string server)
    {
        if (!_queueFullUntil.TryGetValue((userId, server), out var until)) return false;
        if (until > _time.GetUtcNow()) return true;
        _queueFullUntil.TryRemove(KeyValuePair.Create((userId, server), until));
        return false;
    }

    // ── Service account negative cache (BIGIS #55 C) ──
    /// <summary>How long a refused service-account sign-in is remembered before iPop tries again.</summary>
    public static readonly TimeSpan ServiceFailureFor = TimeSpan.FromMinutes(10);
    private sealed record ServiceFailureEntry(DateTimeOffset Until, NasFailure Failure);
    private volatile ServiceFailureEntry? _serviceFailure;

    /// <summary>Remembers a failed service sign-in: refusals for 10 min, no answer for the unreachable window.</summary>
    public void RecordServiceFailure(NasFailure failure)
    {
        var span = failure == NasFailure.Unreachable ? UnreachableFor : ServiceFailureFor;
        _serviceFailure = new ServiceFailureEntry(_time.GetUtcNow() + span, failure);
    }

    public void ClearServiceFailure() => _serviceFailure = null;

    public bool TryGetServiceFailure(out NasFailure failure)
    {
        var f = _serviceFailure;
        failure = f?.Failure ?? NasFailure.None;
        return f is not null && f.Until > _time.GetUtcNow();
    }

    // ── Per-user stored-login negative cache (BIGIS #55 review) ──
    /// <summary>
    /// A stored login refused for a reason that does not invalidate the row (expired password, code asked,
    /// other DSM error) is not retried on every request: the next requests answer from here until it expires,
    /// the user signs in again, or the credential is cleared.
    /// </summary>
    public static readonly TimeSpan StoredFailureFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan StoredOtherFailureFor = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<(Guid, string), (DateTimeOffset Until, NasFailure Failure)> _storedFailures = new();

    public void RecordStoredFailure(Guid userId, string server, NasFailure failure)
    {
        if (failure is not (NasFailure.PasswordExpired or NasFailure.OtpRequired or NasFailure.Other)) return;
        var span = failure == NasFailure.Other ? StoredOtherFailureFor : StoredFailureFor;
        _storedFailures[(userId, server)] = (_time.GetUtcNow() + span, failure);
    }

    public bool TryGetStoredFailure(Guid userId, string server, out NasFailure failure)
    {
        failure = NasFailure.None;
        if (!_storedFailures.TryGetValue((userId, server), out var f)) return false;
        if (f.Until <= _time.GetUtcNow()) { _storedFailures.TryRemove((userId, server), out _); return false; }
        failure = f.Failure;
        return true;
    }

    public void ClearStoredFailure(Guid userId, string server) => _storedFailures.TryRemove((userId, server), out _);

    private readonly ConcurrentDictionary<(Guid, string), NasSession> _sids = new();
    private readonly ConcurrentDictionary<(Guid, string), SemaphoreSlim> _locks = new();

    public string? ServiceSid { get; set; }
    public SemaphoreSlim ServiceLock { get; } = new(1, 1);

    public bool TryGet(Guid userId, string server, out string sid)
    {
        var found = TryGetSession(userId, server, out var s);
        sid = found ? s.Sid : "";
        return found;
    }

    public bool TryGetSession(Guid userId, string server, out NasSession session) => _sids.TryGetValue((userId, server), out session);

    public void Set(Guid userId, string server, NasSession session) => _sids[(userId, server)] = session;

    public void Remove(Guid userId, string server) => _sids.TryRemove((userId, server), out _);

    public void RemoveAll(Guid userId)
    {
        foreach (var k in _sids.Keys.Where(k => k.Item1 == userId).ToList())
            _sids.TryRemove(k, out _);
    }

    // ── What the user did last on a site (typed a sign-in, disconnected), for answers that come late ──
    private long _changes;
    private readonly ConcurrentDictionary<(Guid, string), long> _lastChange = new();
    private readonly ConcurrentDictionary<(Guid, string), SemaphoreSlim> _changeLocks = new();

    /// <summary>A number for something the user starts now; a later action has a higher one.</summary>
    public long NextChange() => Interlocked.Increment(ref _changes);
    public void RecordChange(Guid userId, string server, long ticket) =>
        _lastChange.AddOrUpdate((userId, server), ticket, (_, last) => Math.Max(last, ticket));
    /// <summary>Has something the user started after <paramref name="ticket"/> already been carried out?</summary>
    public bool IsSuperseded(Guid userId, string server, long ticket) => _lastChange.GetValueOrDefault((userId, server)) > ticket;

    /// <summary>
    /// Held while the stored row and the session change together. Unlike <see cref="LockFor"/> never while the NAS is
    /// asked, so disconnecting does not wait for a slow NAS. Taken inside LockFor, never the other way round.
    /// </summary>
    public SemaphoreSlim ChangeLockFor(Guid userId, string server) => _changeLocks.GetOrAdd((userId, server), _ => new SemaphoreSlim(1, 1));

    private readonly ConcurrentDictionary<string, (DateTime Until, string? Cause, bool NoConnection)> _unreachableUntil = new(StringComparer.OrdinalIgnoreCase);
    public static readonly TimeSpan UnreachableFor = TimeSpan.FromSeconds(30);

    /// A NAS that just failed to answer (timeout, connection refused): requests in the next 30 s fail at once
    /// instead of each waiting for the connect timeout again behind the login lock (a Files page fires three).
    /// <paramref name="noConnection"/>: the connection itself failed, so the NAS is down for people with a live session too.
    /// A slow answer or an HTTP error is not that: it only holds back new sign-ins.
    public void MarkUnreachable(string server, DateTime nowUtc, string? cause = null, bool noConnection = false) =>
        _unreachableUntil[server] = (nowUtc + UnreachableFor, cause, noConnection);
    public void MarkReachable(string server) => _unreachableUntil.TryRemove(server, out _);
    public bool IsUnreachable(string server, DateTime nowUtc) => TryGetUnreachable(server, nowUtc, out _, out _);

    public bool HasNoConnection(string server, DateTime nowUtc, out string? cause)
    {
        var found = _unreachableUntil.TryGetValue(server, out var m) && m.NoConnection && m.Until > nowUtc;
        cause = found ? m.Cause : null;
        return found;
    }

    /// A call on a live session got an answer: a "no connection" mark is out of date. Other marks stay (they are about signing in).
    public void MarkConnected(string server)
    {
        if (_unreachableUntil.TryGetValue(server, out var m) && m.NoConnection)
            _unreachableUntil.TryRemove(KeyValuePair.Create(server, m));
    }

    /// The mark's cause and when it was set (one user's failure, shown honestly to everyone else as "checked hh:mm by iPop").
    public bool TryGetUnreachable(string server, DateTime nowUtc, out string? cause, out DateTime markedAtUtc)
    {
        var found = _unreachableUntil.TryGetValue(server, out var m) && m.Until > nowUtc;
        (cause, markedAtUtc) = found ? (m.Cause, m.Until - UnreachableFor) : (null, default);
        return found;
    }

    // ── Last sign-in outcome per (user, server): the honest per-site status (BIGIS #55) ──
    private readonly ConcurrentDictionary<(Guid, string), (NasFailure Failure, DateTime AtUtc, string? Cause)> _outcomes = new();

    public void RecordOutcome(Guid userId, string server, NasFailure failure, string? cause = null) =>
        _outcomes[(userId, server)] = (failure, DateTime.UtcNow, cause);

    public bool TryGetOutcome(Guid userId, string server, out NasFailure failure, out DateTime atUtc) =>
        TryGetOutcome(userId, server, out failure, out atUtc, out _);

    public bool TryGetOutcome(Guid userId, string server, out NasFailure failure, out DateTime atUtc, out string? cause)
    {
        var found = _outcomes.TryGetValue((userId, server), out var o);
        (failure, atUtc, cause) = (o.Failure, o.AtUtc, o.Cause);
        return found;
    }

    public void ForgetOutcome(Guid userId, string server) => _outcomes.TryRemove((userId, server), out _);

    /// <summary>One login per (user, server) at a time: the page fires list + storage together.</summary>
    public SemaphoreSlim LockFor(Guid userId, string server) => _locks.GetOrAdd((userId, server), _ => new SemaphoreSlim(1, 1));
}
