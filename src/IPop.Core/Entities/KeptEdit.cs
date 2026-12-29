namespace IPop.Core.Entities;

/// <summary>
/// An ONLYOFFICE save iPop refused or could not store on the NAS. The Document Server keeps the edited document under
/// <see cref="DocKey"/>; the key is stored here because iPop can't compute it again once the file on the NAS has changed.
/// </summary>
public class KeptEdit
{
    public Guid Id { get; set; }
    public required string DocKey { get; set; }
    public required string Server { get; set; }
    public required string Path { get; set; }

    /// <see cref="KeptEditReasons"/>
    public required string Reason { get; set; }
    /// <see cref="KeptEditStates"/>
    public required string State { get; set; }

    /// The last refusal: the copy is kept for 30 days from here.
    public DateTime RefusedAt { get; set; }
    /// When the document was last opened with this key; the clean-up leaves it alone for a while.
    public DateTime? OpenedAt { get; set; }
    /// When the copy stopped being there (saved, expired, missing).
    public DateTime? ClosedAt { get; set; }

    public List<KeptEditAuthor> Authors { get; set; } = [];
}

/// <summary>Someone whose edits are in the copy. Only they hear about it and may download it.</summary>
public class KeptEditAuthor
{
    public Guid KeptEditId { get; set; }
    public Guid UserId { get; set; }
    /// When this person last fetched the current copy; a newer copy clears it.
    public DateTime? DownloadedAt { get; set; }
    public User User { get; set; } = default!;
}

public static class KeptEditStates
{
    public const string Editing = "editing";       // refused while the document is still open: no copy yet
    public const string Available = "available";
    public const string Saved = "saved";           // a later save was stored on the NAS
    public const string Expired = "expired";
    public const string Missing = "missing";
}

public static class KeptEditReasons
{
    public const string AccountChanged = "account_changed";
    public const string SignedOut = "signed_out";
    public const string NoAccess = "no_access";
    public const string NasError = "nas_error";
}
