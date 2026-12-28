using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// Columns and tables behind tags, grouping, Needs action, Done and Important only (migration NotificationFocus).
internal static class NotificationFocusModel
{
    public static void Configure(ModelBuilder b)
    {
        b.Entity<NotificationRequest>().Property(x => x.TagMask).HasDefaultValue((short)0);
        b.Entity<NotificationDelivery>(e =>
        {
            e.Property(x => x.TargetKey).HasMaxLength(64);
            e.Property(x => x.Level).HasMaxLength(8);
            e.Property(x => x.Needs).HasMaxLength(12);
            e.Property(x => x.QuietReason).HasMaxLength(16);
            e.HasIndex(x => new { x.UserId, x.TargetKey });
            e.HasIndex(x => new { x.UserId, x.Needs }).HasFilter("\"Needs\" IS NOT NULL AND \"NeedsResolvedAt\" IS NULL")
                .HasDatabaseName("IX_NotificationDeliveries_OpenNeeds");
        });
        b.Entity<NotificationPreference>().Property(x => x.TagFilter).HasMaxLength(40);
        b.Entity<NotificationSenderRule>(e =>
        {
            e.HasKey(x => new { x.UserId, x.SenderId });
            e.Property(x => x.Rule).HasMaxLength(16);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.SenderId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ImportantOnlyOverride>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.SetById).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
