using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// MailTags: the table behind subject tags ([KPI], [SIGN]…). Official tags (OwnerUserId null) are seeded here.
/// MailOfficialTags: which official tags the sender picked for a mail.
internal static class MailTagModel
{
    private static readonly DateTime Seeded = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);

    public static void Configure(ModelBuilder b)
    {
        b.Entity<MailTag>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(20);
            e.Property(x => x.NormalizedName).HasMaxLength(20);
            e.Property(x => x.Color).HasMaxLength(9);
            e.Property(x => x.Description).HasMaxLength(200);
            // Official names are unique among themselves; personal names are unique per user.
            e.HasIndex(x => x.NormalizedName).IsUnique().HasFilter("\"OwnerUserId\" IS NULL").HasDatabaseName("IX_MailTags_Official_Name");
            e.HasIndex(x => new { x.OwnerUserId, x.NormalizedName }).IsUnique().HasFilter("\"OwnerUserId\" IS NOT NULL").HasDatabaseName("IX_MailTags_Owner_Name");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasData(
                Official("5d1a0001-7a11-4c0e-9a10-6f4d00000001", "KPI", "#3a86c8", "Performance targets and KPI reporting", 10),
                Official("5d1a0002-7a11-4c0e-9a10-6f4d00000002", "SIGN", "#2e9e5b", "Needs a signature or approval", 20),
                Official("5d1a0003-7a11-4c0e-9a10-6f4d00000003", "INFO", "#6f8290", "For your information, no action", 30),
                Official("5d1a0004-7a11-4c0e-9a10-6f4d00000004", "URGENT", "#e5372b", "Needs attention today", 40));
        });
        b.Entity<MailOfficialTag>(e =>
        {
            e.HasKey(x => new { x.MailId, x.TagId });
            e.HasOne(x => x.Mail).WithMany().HasForeignKey(x => x.MailId).OnDelete(DeleteBehavior.Cascade);
            // An official tag is only ever switched off, never deleted.
            e.HasOne(x => x.Tag).WithMany().HasForeignKey(x => x.TagId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static MailTag Official(string id, string name, string color, string meaning, int order) => new()
    {
        Id = Guid.Parse(id), OwnerUserId = null, Name = name, NormalizedName = name, Color = color,
        Description = meaning, SortOrder = order, IsActive = true, CreatedAt = Seeded, UpdatedAt = Seeded,
    };
}
