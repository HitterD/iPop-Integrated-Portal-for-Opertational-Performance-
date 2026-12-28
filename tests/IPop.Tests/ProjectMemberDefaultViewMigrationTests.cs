using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace IPop.Tests;

/// Theme D2: the ProjectMemberDefaultView migration only adds one nullable column (up) and removes only those (down).
/// Rows that exist today keep every value; nothing is rewritten. (Applied up, down, up on a real PostgreSQL by hand before the PR.)
public class ProjectMemberDefaultViewMigrationTests
{
    private static (IReadOnlyList<MigrationOperation> Up, IReadOnlyList<MigrationOperation> Down) Operations()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_ProjectMemberDefaultView")));
        var m = migrations.CreateMigration(entry.Value, db.Database.ProviderName!);
        return (m.UpOperations, m.DownOperations);
    }

    [Fact]
    public void Up_adds_only_one_nullable_column_without_a_default()
    {
        var (up, _) = Operations();
        var cols = up.OfType<AddColumnOperation>().ToList();
        Assert.Equal(up.Count, cols.Count);   // nothing but AddColumn
        Assert.Equal(["ProjectMembers.DefaultViewId"], cols.Select(c => $"{c.Table}.{c.Name}"));
        Assert.All(cols, c => { Assert.True(c.IsNullable); Assert.Null(c.DefaultValue); Assert.Null(c.DefaultValueSql); });
    }

    [Fact]
    public void Down_drops_only_those_columns()
    {
        var (up, down) = Operations();
        Assert.Equal(down.Count, down.OfType<DropColumnOperation>().Count());
        Assert.Equal(up.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Order(), down.OfType<DropColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Order());
    }
}
