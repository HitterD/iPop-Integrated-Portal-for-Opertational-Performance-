using IPop.Application.Mail;

namespace IPop.Web.Services;

/// What picking an official tag does for the recipients, in one short line (Tag menu and the line under the subject).
public sealed record MailTagEffect(string Icon, string Text, bool Hot = false)
{
    /// Null for personal tags and for official tags Admin added: they have no effect on notifications.
    public static MailTagEffect? Of(MailTagDto tag) => !tag.IsOfficial ? null : MailSubjectTags.Normalize(tag.Name) switch
    {
        MailOfficialTags.Urgent => new("bell-ring", "Notifies recipients immediately", true),
        MailOfficialTags.Sign => new("pen-line", "Notifies, and stays in Needs action until signed"),
        MailOfficialTags.Kpi => new("bell", "Shows a quiet pop-up, no sound"),
        MailOfficialTags.Info => new("inbox", "Goes to the list only, no pop-up"),
        _ => null,
    };

    /// Several tags: the strongest one decides.
    public static MailTagEffect? Strongest(IEnumerable<MailTagDto> tags)
        => MailOfficialTags.StrongestFirst(tags.Where(t => t.IsOfficial)).Select(Of).FirstOrDefault(e => e is not null);
}
