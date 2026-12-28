using IPop.Application.Auth;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace IPop.Tests;

/// Item 69: the prod migrate Job (`--migrate-only`, Production, every Argo CD sync) used to run DevSeed,
/// which reset the existing ipopadmin to a password published in source and re-granted Admin to a fixed NIK.
public class StartupSeedTests
{
    private sealed class FakeHasher : IPasswordHasher
    {
        public string Hash(string password) => "h:" + password;
        public bool Verify(string hash, string password) => hash == "h:" + password;
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private const bool Production = false, Development = true;

    private static Task Run(IPopDbContext db, string? password, bool isDevelopment, ILogger? logger = null) =>
        StartupSeed.RunAsync(db, new FakeHasher(), password, isDevelopment, logger ?? new ListLogger());

    [Fact]
    public async Task Production_migrate_does_not_touch_an_existing_admin()
    {
        using var t = new TestDb();
        var stamp = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var lockedUntil = stamp.AddYears(1);
        var admin = t.AddUser("ipopadmin", active: false, passwordHash: "h:rotated-by-a-human", mustChange: true);
        admin.FailedLoginCount = 7;
        admin.LockedUntil = lockedUntil;
        admin.UpdatedAt = stamp;
        await t.Db.SaveChangesAsync();

        await Run(t.Db, "secret-from-k8s-store", Production);
        await Run(t.Verify(), "secret-from-k8s-store", Production);   // a second sync

        var db = t.Verify();
        var after = await db.Users.SingleAsync(u => u.Nik == "ipopadmin");
        Assert.Equal("h:rotated-by-a-human", after.PasswordHash);
        Assert.True(after.MustChangePassword);
        Assert.False(after.IsActive);
        Assert.Equal(7, after.FailedLoginCount);
        Assert.Equal(lockedUntil, after.LockedUntil);
        Assert.Equal(stamp, after.UpdatedAt);
        Assert.False(await db.UserRoles.AnyAsync(ur => ur.UserId == admin.Id));   // no role granted either
    }

    [Fact]
    public async Task Production_migrate_does_not_run_DevSeed()
    {
        using var t = new TestDb();
        await Run(t.Db, password: null, Production);

        var db = t.Verify();
        Assert.False(await db.Users.AnyAsync());          // no demo user, no admin without a secret
        Assert.False(await db.Departments.AnyAsync(d => d.Code == "IT-INFRA"));
        // Reference data still lands.
        Assert.True(await db.Roles.AnyAsync(r => r.Name == "Admin"));
        Assert.True(await db.Permissions.AnyAsync(p => p.Code == "admin.users"));
        Assert.True(await db.ProjectTemplates.AnyAsync());
    }

    [Fact]
    public async Task DevSeed_refuses_to_run_outside_Development()
    {
        using var t = new TestDb();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DevSeed.EnsureSeededAsync(t.Db, isDevelopment: false));
        Assert.False(await t.Verify().Users.AnyAsync());
    }

    [Fact]
    public async Task Admin_is_created_only_when_missing_and_only_with_the_configured_password()
    {
        using var t = new TestDb();
        await Run(t.Db, "first-install-secret-1", Production);

        var db = t.Verify();
        var admin = await db.Users.SingleAsync(u => u.Nik == "ipopadmin");
        Assert.Equal("h:first-install-secret-1", admin.PasswordHash);
        Assert.True(admin.MustChangePassword);
        Assert.True(admin.IsActive);
        var adminRole = await db.Roles.SingleAsync(r => r.Name == "Admin");
        Assert.True(await db.UserRoles.AnyAsync(ur => ur.UserId == admin.Id && ur.RoleId == adminRole.Id));

        // A later sync with a different (or rotated) secret changes nothing.
        await Run(t.Verify(), "another-secret-value-2", Production);
        Assert.Equal("h:first-install-secret-1", (await t.Verify().Users.SingleAsync(u => u.Nik == "ipopadmin")).PasswordHash);
        Assert.Equal(1, await t.Verify().Users.CountAsync(u => u.Nik == "ipopadmin"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_password_skips_the_admin_and_warns(string? password)
    {
        using var t = new TestDb();
        var log = new ListLogger();
        await Run(t.Db, password, Production, log);

        Assert.False(await t.Verify().Users.AnyAsync(u => u.Nik == "ipopadmin"));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("ipopadmin"));
    }

    [Theory]
    [InlineData("tiny-pw")]
    [InlineData("fifteen-chars!!")]      // 15: one short of the minimum
    public async Task Bootstrap_password_shorter_than_16_is_refused_with_a_warning(string password)
    {
        using var t = new TestDb();
        var log = new ListLogger();
        await Run(t.Db, password, Production, log);

        Assert.False(await t.Verify().Users.AnyAsync(u => u.Nik == "ipopadmin"));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("ipopadmin") && e.Message.Contains("16"));
        Assert.DoesNotContain(password, log.Entries.Select(e => e.Message).Aggregate("", (a, m) => a + m));
    }

    [Fact]
    public async Task Bootstrap_password_of_exactly_16_is_accepted()
    {
        using var t = new TestDb();
        Assert.Equal(AdminBootstrap.Result.Created, await AdminBootstrap.EnsureAsync(
            Seeded(t), new FakeHasher(), "sixteen-chars-ok", new ListLogger()));
        Assert.Equal("h:sixteen-chars-ok", (await t.Verify().Users.SingleAsync(u => u.Nik == "ipopadmin")).PasswordHash);
    }

    private static IPopDbContext Seeded(TestDb t)
    {
        t.Db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = "Admin" });
        t.Db.SaveChanges();
        return t.Db;
    }

    [Theory]
    [InlineData(Production)]
    [InlineData(Development)]
    public async Task The_CTO_NIK_is_never_granted_Admin(bool isDevelopment)
    {
        using var t = new TestDb();
        var cto = t.AddUser("20080115");
        await Run(t.Db, "cto-check-secret-16+", isDevelopment);
        await Run(t.Verify(), "cto-check-secret-16+", isDevelopment);

        var db = t.Verify();
        Assert.False(await db.UserRoles.AnyAsync(ur => ur.UserId == cto.Id));
    }

    [Fact]
    public async Task Development_still_seeds()
    {
        using var t = new TestDb();
        await Run(t.Db, password: null, Development);

        var db = t.Verify();
        Assert.True(await db.Roles.AnyAsync(r => r.Name == "Employee"));
        Assert.True(await db.Permissions.AnyAsync(p => p.Code == "chat.send"));
        var demo = await db.Users.SingleAsync(u => u.Nik == "20140312");
        Assert.Null(demo.PasswordHash);
        Assert.True(demo.MustChangePassword);

        // Development with a bootstrap password: admin created from it, demo user skipped (users exist).
        using var t2 = new TestDb();
        await Run(t2.Db, "dev-secret-long-enough", Development);
        var db2 = t2.Verify();
        Assert.Equal("h:dev-secret-long-enough", (await db2.Users.SingleAsync(u => u.Nik == "ipopadmin")).PasswordHash);
        Assert.False(await db2.Users.AnyAsync(u => u.Nik == "20140312"));
    }

    [Fact]
    public async Task Development_does_not_touch_an_existing_admin_either()
    {
        using var t = new TestDb();
        var admin = t.AddUser("ipopadmin", active: false, passwordHash: "h:mine", mustChange: false);
        await Run(t.Db, "dev-secret-long-enough", Development);

        var after = await t.Verify().Users.SingleAsync(u => u.Id == admin.Id);
        Assert.Equal("h:mine", after.PasswordHash);
        Assert.False(after.IsActive);
    }

    [Fact]
    public void No_hardcoded_admin_password_and_no_direct_DevSeed_call_in_startup()
    {
        var root = NotifierLinkTests.RepoRoot();
        var leaked = "Admin" + "123!";   // split so this file does not match itself
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(root, "*.ps1", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "deploy"), "*.*", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
        Assert.Empty(files.Where(f => File.ReadAllText(f).Contains(leaked, StringComparison.Ordinal)));

        var program = File.ReadAllText(Path.Combine(root, "src", "IPop.Api", "Program.cs"));
        Assert.DoesNotContain("DevSeed.", program, StringComparison.Ordinal);
        Assert.Contains("StartupSeed.RunAsync", program, StringComparison.Ordinal);
    }
}
