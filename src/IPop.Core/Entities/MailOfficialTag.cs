namespace IPop.Core.Entities;

/// An official tag the sender picked from the Tag menu for this mail (drafts and scheduled mail too). The "[KPI]" in the
/// subject is only how readers see it; this row is what other modules act on.
public class MailOfficialTag
{
    public Guid MailId { get; set; }
    public Guid TagId { get; set; }

    public Mail Mail { get; set; } = default!;
    public MailTag Tag { get; set; } = default!;
}
