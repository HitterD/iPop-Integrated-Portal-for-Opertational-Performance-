namespace IPop.Infrastructure.Auth;

/// Wrong passwords that a registered app (OIDC password grant, e.g. iDesk) sent for an account, counted per
/// (app, account) instead of on the account itself: iDesk tries the iPop password after every failed iDesk sign-in,
/// so its typos used to lock the person out of iPop. Same limit as the account lock (5 per 15 minutes, then refused
/// to that app until the window ends), so guessing through the app is no faster. In memory: one API replica.
public sealed class ClientLoginAttempts(TimeProvider? clock = null)
{
    public static readonly ClientLoginAttempts Shared = new();
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly LoginThrottle inner = new(MaxFailures, Window, clock);

    private static string Key(string client, string nik) => client + "\n" + nik;
    public bool IsBlocked(string client, string nik) => inner.IsBlocked(Key(client, nik));
    public void RecordFailure(string client, string nik) => inner.RecordFailure(Key(client, nik));
    public void RecordSuccess(string client, string nik) => inner.RecordSuccess(Key(client, nik));
}
