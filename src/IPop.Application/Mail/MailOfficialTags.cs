namespace IPop.Application.Mail;

/// The official tags the product gives a meaning to. Which ones a mail carries is DATA (table MailOfficialTags, field
/// officialTagIds): only a tag picked from the Tag menu counts. "[URGENT]" typed in a subject and personal tags never do.
/// They are recognised by the id they are seeded with (MailTagModel), never by name.
public static class MailOfficialTags
{
    public static readonly Guid Kpi = Guid.Parse("5d1a0001-7a11-4c0e-9a10-6f4d00000001");
    public static readonly Guid Sign = Guid.Parse("5d1a0002-7a11-4c0e-9a10-6f4d00000002");
    public static readonly Guid Info = Guid.Parse("5d1a0003-7a11-4c0e-9a10-6f4d00000003");
    public static readonly Guid Urgent = Guid.Parse("5d1a0004-7a11-4c0e-9a10-6f4d00000004");

    /// How URGENT is written in a subject (MailSubjectTags.WithoutInheritedUrgent reads text, which has no id).
    public const string UrgentName = "URGENT";

    private static readonly Guid[] Strength = [Urgent, Sign, Kpi, Info];

    /// Several tags on one mail: the strongest decides (URGENT, SIGN, KPI, INFO; any other official tag comes after them).
    public static int Rank(Guid tagId) => Array.IndexOf(Strength, tagId) is var i && i >= 0 ? i : Strength.Length;

    public static IEnumerable<MailTagDto> StrongestFirst(IEnumerable<MailTagDto> tags) => tags.OrderBy(t => Rank(t.Id)).ThenBy(t => t.SortOrder);
}
