using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace IPop.Tests;

/// Theme A2: the ProjectStatusSets migration only adds one table (up) and removes only that table (down), so nothing
/// that exists today (projects, statuses, tasks) is touched by the deploy.
public class ProjectStatusSetsMigrationTests
{
    private static (IReadOnlyList<MigrationOperation> Up, IReadOnlyList<MigrationOperation> Down) Operations()
    {
        using var db = new IPopDbContext(new DbContextOptionsBuilder<IPopDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=not_used;Username=not_used;Password=not_used").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(migrations.Migrations.Where(x => x.Key.EndsWith("_ProjectStatusSets")));
        var m = migrations.CreateMigration(entry.Value, db.Database.ProviderName!);
        return (m.UpOperations, m.DownOperations);
    }

    [Fact]
    public void Up_creates_only_the_table_with_its_two_indexes_and_two_set_null_foreign_keys()
    {
        var (up, _) = Operations();
        var table = Assert.Single(up.OfType<CreateTableOperation>());
        Assert.Equal("ProjectStatusSets", table.Name);
        Assert.Equal(["Id", "Name", "OwnerId", "DepartmentId", "IsBuiltIn", "SortOrder", "StatusesJson", "CreatedAt", "UpdatedAt"], table.Columns.Select(c => c.Name));
        Assert.Equal(60, table.Columns.Single(c => c.Name == "Name").MaxLength);
        Assert.All(table.Columns.Where(c => c.Name is "OwnerId" or "DepartmentId"), c => Assert.True(c.IsNullable));
        Assert.All(table.ForeignKeys, fk => Assert.Equal(ReferentialAction.SetNull, fk.OnDelete));
        Assert.Equal(["Departments", "Users"], table.ForeignKeys.Select(fk => fk.PrincipalTable).Order());
        Assert.Equal(["IX_ProjectStatusSets_DepartmentId", "IX_ProjectStatusSets_OwnerId"], up.OfType<CreateIndexOperation>().Select(i => i.Name).Order());
        Assert.Equal(1 + 2, up.Count);   // the table and its indexes; no data operation, no existing table touched
    }

    [Fact]
    public void Down_drops_only_that_table()
    {
        var (_, down) = Operations();
        var drop = Assert.Single(down);
        Assert.Equal("ProjectStatusSets", Assert.IsType<DropTableOperation>(drop).Name);
    }
}
