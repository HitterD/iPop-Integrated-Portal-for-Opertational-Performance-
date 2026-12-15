using IPop.Api.Endpoints;
using IPop.Core.Entities;
using IPop.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPop.Tests.NasConnect;

/// BIGIS #55 G: the one-time SPJ reset clears IsInvalid/InvalidatedAt for site spj only, is idempotent,
/// and only runs when an admin (or BIGIS with the SQL script) triggers it.
public class NasSpjResetTests
{
    private static void Row(TestDb t, Guid user, string server, bool invalid) =>
        t.Db.SynologyCredentials.Add(new SynologyCredential
        {
            UserId = user, Server = server, Username = "u", ProtectedPassword = "p", IsInvalid = invalid,
            InvalidatedAt = invalid ? new DateTime(2026, 12, 11, 8, 44, 1, DateTimeKind.Utc) : null, UpdatedAt = DateTime.UtcNow,
        });

    [Fact]
    public async Task Resets_only_invalid_spj_rows_and_is_idempotent()
    {
        using var t = new TestDb();
        var a = t.AddUser("98001"); var b = t.AddUser("98002");
        Row(t, a.Id, "spj", true); Row(t, b.Id, "spj", true); Row(t, a.Id, "krw", true); Row(t, b.Id, "smg", false);
        await t.Db.SaveChangesAsync();

        Assert.Equal(2, await SynologyCredentialRepair.ResetSpjAsync(t.Verify(), default));
        Assert.Equal(0, await SynologyCredentialRepair.ResetSpjAsync(t.Verify(), default));

        await using var v = t.Verify();
        var rows = await v.SynologyCredentials.AsNoTracking().ToListAsync();
        Assert.All(rows.Where(r => r.Server == "spj"), r => { Assert.False(r.IsInvalid); Assert.Null(r.InvalidatedAt); });
        var krw = rows.Single(r => r.Server == "krw");
        Assert.True(krw.IsInvalid);                 // other sites untouched
        Assert.NotNull(krw.InvalidatedAt);
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([NotifierLinkTests.RepoRoot(), .. parts]));

    [Fact]
    public void Sql_script_targets_spj_only_and_is_idempotent()
    {
        var sql = Read("docs", "deploy", "k3s", "files-nas-spj-reset.sql");
        var update = sql[sql.IndexOf("UPDATE", StringComparison.Ordinal)..];
        Assert.Contains("WHERE \"Server\" = 'spj' AND \"IsInvalid\" = true", update);
        Assert.Contains("\"InvalidatedAt\" = NULL", update);
        foreach (var other in new[] { "'krw'", "'jtb'", "'smg'", "'ict'" }) Assert.DoesNotContain(other, sql);
        Assert.Equal(1, sql.Split("UPDATE").Length - 1);
        Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reset_is_manual_admin_only_never_on_startup_or_in_a_migration()
    {
        var endpoint = Read("src", "IPop.Api", "Endpoints", "FileAdminEndpoints.cs");
        Assert.Contains("RequireAuthorization(\"AdminOnly\")", endpoint);
        Assert.Contains("ResetConfirmation", endpoint);

        var callers = Directory.EnumerateFiles(Path.Combine(NotifierLinkTests.RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("ResetSpjAsync"))
            .Select(Path.GetFileName).OrderBy(x => x).ToArray();
        Assert.Equal(["FileAdminEndpoints.cs", "SynologyCredentialRepair.cs"], callers);
        Assert.Equal("spj-allow-list-confirmed", FileAdminEndpoints.ResetConfirmation);
    }
}
