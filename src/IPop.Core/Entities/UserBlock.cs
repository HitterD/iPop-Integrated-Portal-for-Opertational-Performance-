namespace IPop.Core.Entities;

/// <summary>
/// Composite PK: (UserId, BlockedUserId).
/// Left over from "Block contact", removed 2026-12-28: only the table is kept, no code reads or writes it.
/// </summary>
public class UserBlock
{
    public Guid UserId { get; set; }
    public Guid BlockedUserId { get; set; }
    public DateTime CreatedAt { get; set; }

    public User User { get; set; } = default!;
    public User BlockedUser { get; set; } = default!;
}
