using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// Connected calendars and the ICS feed (#110). Kept out of IPopDbContext.cs, already over the file limit.
/// CalendarEvent's own Source/ExternalId lengths stay next to the rest of CalendarEvent in IPopDbContext.
public static class ExternalCalendarModelConfiguration
{
    public static void Apply(ModelBuilder b)
    {
        b.Entity<ExternalCalendarAccount>(e =>
        {
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => new { x.UserId, x.Provider, x.AccountEmail }).IsUnique();
            e.Property(x => x.Provider).HasMaxLength(16);
            e.Property(x => x.AccountEmail).HasMaxLength(320);
            e.Property(x => x.ProtectedSecret).HasMaxLength(4000);
            e.Property(x => x.CalendarsJson).HasMaxLength(16000);
            e.Property(x => x.DefaultPrivate).HasDefaultValue(true);
            e.Property(x => x.LastError).HasMaxLength(300);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CalendarIcsFeed>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.UserId);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CalendarEvent>(e =>
        {
            e.Property(x => x.ExternalCalendarName).HasMaxLength(200);
            e.HasIndex(x => x.ExternalAccountId);
            // Disconnecting an account (or the user) removes its mirrors in the same statement.
            e.HasOne<ExternalCalendarAccount>().WithMany().HasForeignKey(x => x.ExternalAccountId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
