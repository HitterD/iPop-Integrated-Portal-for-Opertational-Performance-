using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace IPop.Infrastructure.Persistence;

/// Pilot list of the app release channels (kept out of IPopDbContext.cs, already over the file limit).
public sealed class AppReleasePilotConfiguration : IEntityTypeConfiguration<AppReleasePilot>
{
    public void Configure(EntityTypeBuilder<AppReleasePilot> e)
    {
        e.ToTable("AppReleasePilots");
        e.Property(x => x.Nik).HasMaxLength(32);
        e.Property(x => x.App).HasMaxLength(16);
        e.Property(x => x.AddedBy).HasMaxLength(32);
        e.HasIndex(x => new { x.App, x.Nik }).IsUnique();
    }
}
