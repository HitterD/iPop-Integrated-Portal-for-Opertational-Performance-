using IPop.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPop.Infrastructure.Persistence;

/// Group events of people who left the group. Kept out of IPopDbContext.cs, already over the file limit.
public static class GroupEventModelConfiguration
{
    public static void Apply(ModelBuilder b) => b.Entity<MeetingWithdrawnAttendee>(e =>
    {
        e.HasKey(x => new { x.MeetingId, x.UserId });
        e.HasIndex(x => x.UserId);
        e.Property(x => x.RsvpStatus).HasMaxLength(16);
        e.Property(x => x.Note).HasMaxLength(1000);
        e.HasOne<Meeting>().WithMany().HasForeignKey(x => x.MeetingId).OnDelete(DeleteBehavior.Cascade);
        e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    });
}
