using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// Admin → Event types (#206). Kept out of IPopDbContext.cs, already over the file limit. The four built-ins are HasData
/// with fixed ids, so the migration inserts them once and every later migrate (the k3s migrate Job on each Sync) is a no-op.
public static class CalendarEventTypeModelConfiguration
{
    public static void Apply(ModelBuilder b)
    {
        b.Entity<CalendarEventType>(e =>
        {
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.Slug).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(60);
            e.Property(x => x.Icon).HasMaxLength(32);
            e.Property(x => x.Color).HasMaxLength(16);
            e.HasData(CalendarEventTypes.BuiltIns());
        });
        b.Entity<CalendarEvent>(e =>
        {
            e.HasIndex(x => x.CustomTypeId);
            e.HasOne(x => x.CustomType).WithMany().HasForeignKey(x => x.CustomTypeId).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
