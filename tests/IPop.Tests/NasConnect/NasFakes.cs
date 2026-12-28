using System.Text;
using IPop.Application.Files;
using IPop.Infrastructure.Files;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests.NasConnect;

/// Fake DSM for BIGIS #55 tests: never touches a real NAS.
internal sealed class FakeNasGateway : ISynologyGateway
{
    public Func<string, string, string, CancellationToken, Task<string>>? OnAuth;
    public Func<string, string, CancellationToken, Task<IReadOnlyList<string>>>? OnShares;
    public readonly List<(string Server, string User)> Logins = [];
    public int AuthCalls => Logins.Count;

    /// DSM refuses the sign-in with this SYNO.API.Auth code (what HttpSynologyGateway throws).
    public static SynoException Refused(int code) => new($"Synology auth failed (code {code})", code, authFailure: true);

    public Task<string> AuthAsync(string server, string u, string p, CancellationToken ct)
    {
        lock (Logins) Logins.Add((server, u));
        return OnAuth is not null ? OnAuth(server, u, p, ct) : Task.FromResult("sid-" + server);
    }
    public readonly List<string> Closed = [];
    private readonly SemaphoreSlim _closed = new(0);
    public Task LogoutAsync(string server, string sid, CancellationToken ct)
    {
        lock (Closed) Closed.Add(sid);
        _closed.Release();
        return Task.CompletedTask;
    }
    /// The next session closed on the NAS (iPop closes it without anyone waiting for that).
    public async Task<string> NextClosed(TimeSpan limit)
    {
        Assert.True(await _closed.WaitAsync(limit), "no session was closed on the NAS");
        lock (Closed) return Closed[^1];
    }
    public Task<IReadOnlyList<string>> ListSharesAsync(string server, string sid, CancellationToken ct)
        => OnShares is not null ? OnShares(server, sid, ct) : Task.FromResult<IReadOnlyList<string>>(["/home"]);
    public Task<IReadOnlyList<SynoItem>> ListFolderAsync(string server, string sid, string path, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SynoItem>>([]);
    public Task<Stream> DownloadAsync(string server, string sid, string path, CancellationToken ct)
        => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("x")));
    public Task UploadAsync(string server, string sid, string dir, string fn, Stream c, CancellationToken ct) => Task.CompletedTask;
    public Task DeleteAsync(string server, string sid, string path, CancellationToken ct) => Task.CompletedTask;
    public Task RenameAsync(string server, string sid, string path, string name, CancellationToken ct) => Task.CompletedTask;
    public Task CreateFolderAsync(string server, string sid, string folderPath, string name, CancellationToken ct) => Task.CompletedTask;
    public Task CopyMoveAsync(string server, string sid, IEnumerable<string> paths, string destDir, bool removeSrc, bool overwrite, CancellationToken ct) => Task.CompletedTask;
    public Task<SynoShareLink> CreateSharingLinkAsync(string server, string sid, string path, string? password, int? expiresInDays, CancellationToken ct)
        => Task.FromResult(new SynoShareLink("l", "u", path, null, false));
    public Task<IReadOnlyList<SynoShareLink>> ListSharingLinksAsync(string server, string sid, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SynoShareLink>>([]);
    public Task DeleteSharingLinkAsync(string server, string sid, string id, CancellationToken ct) => Task.CompletedTask;
    public Task<SynoStorageInfo> GetStorageInfoAsync(string server, string sid, CancellationToken ct)
        => Task.FromResult(new SynoStorageInfo(server, 1, 2, 1));
}

internal sealed class ListLogger<T> : ILogger<T>
{
    public readonly List<(LogLevel Level, string Text)> Entries = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
    }
}

internal sealed class NasHarness : IDisposable
{
    public TestDb Tdb { get; } = new();
    public FakeNasGateway Gw { get; } = new();
    public SynologySessionCache Cache { get; }
    public ListLogger<FileAccessService> Log { get; } = new();
    public IDataProtectionProvider Protector { get; } = new EphemeralDataProtectionProvider();
    public IConfiguration Cfg { get; }

    public NasHarness(SynologySessionCache? cache = null, Dictionary<string, string?>? cfg = null)
    {
        Cache = cache ?? new SynologySessionCache();
        Cfg = new ConfigurationBuilder().AddInMemoryCollection(cfg ?? []).Build();
    }

    /// A fresh context per call, like one scope per request in production.
    public FileAccessService Svc() => new(new IPop.Infrastructure.Persistence.IPopDbContext(Tdb.Options), Gw, Protector, Cfg, Log, Cache);
    public void Dispose() => Tdb.Dispose();
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}
