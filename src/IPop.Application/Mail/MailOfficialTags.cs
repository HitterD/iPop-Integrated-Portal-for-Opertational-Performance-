namespace IPop.Application.Mail;

/// The official tags the product gives a meaning to. Which ones a mail carries is DATA (table MailOfficialTags, field
/// officialTagIds): only a tag picked from the Tag menu counts. "[URGENT]" typed in a subject and personal tags never do.
public static class MailOfficialTags
{
    public const string Urgent = "URGENT";
    public const string Sign = "SIGN";
    public const string Kpi = "KPI";
    public const string Info = "INFO";

    /// Several tags on one mail: the strongest decides (URGENT, SIGN, KPI, INFO; any other official tag comes after them).
    public static int Rank(string name) => MailSubjectTags.Normalize(name) switch { Urgent => 0, Sign => 1, Kpi => 2, Info => 3, _ => 4 };

    public static IEnumerable<MailTagDto> StrongestFirst(IEnumerable<MailTagDto> tags) => tags.OrderBy(t => Rank(t.Name)).ThenBy(t => t.SortOrder);
}
