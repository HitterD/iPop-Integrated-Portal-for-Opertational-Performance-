namespace IPop.Infrastructure.Auth;

/// Wrong passwords that a registered app (OIDC password grant, e.g. iDesk) sent for an account, counted per
/// (app, account) instead of on the account itself: iDesk tries the iPop password after every failed iDesk sign-in,
/// so its typos used to lock the person out of iPop. Same limit as the account lock (5 per 15 minutes, then refused
/// to that app until the window ends), so guessing through the app is no faster. In memory: one API replica.
/// The API resolves the instance from DI (AuthServices.AddIPopAuth); <see cref="Shared"/> is the fallback for an
/// AuthWorkflow built by hand.
public sealed class ClientLoginAttempts(TimeProvider? clock = null)
{
    public const int MaxFailures = 5;
    public const int WindowMinutes = 15;
    /// Computed, not a static field: #142 had <c>Shared = new()</c> declared above <c>static readonly Window</c>, so the
    /// process-wide instance was built while Window was still TimeSpan.Zero and every failure expired at once
    /// (BIGIS smoke 333: unlimited password guesses through /connect/token).
    public static TimeSpan Window => TimeSpan.FromMinutes(WindowMinutes);

    private static readonly Lazy<ClientLoginAttempts> shared = new(() => new ClientLoginAttempts());
    public static ClientLoginAttempts Shared => shared.Value;

    private readonly LoginThrottle inner = new(MaxFailures, Window, clock);

    /// Keyed by the employee ID as sent, whether or not such an account exists, so the answer is the same for both.
    /// LoginThrottle stores an over-long key (a multi-MB username) as a hash, so it costs one small entry.
    private static string Key(string client, string nik) => client + "\n" + nik;
    public int Failures(string client, string nik) => inner.Failures(Key(client, nik));
    public bool IsBlocked(string client, string nik) => inner.IsBlocked(Key(client, nik));
    public void RecordFailure(string client, string nik) => inner.RecordFailure(Key(client, nik));
    public void RecordSuccess(string client, string nik) => inner.RecordSuccess(Key(client, nik));
}
