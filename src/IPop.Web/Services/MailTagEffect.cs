using IPop.Application.Mail;

namespace IPop.Web.Services;

/// What picking an official tag does for the recipients, in one short line (Tag menu and the line under the subject).
public sealed record MailTagEffect(string Icon, string Text, bool Hot = false)
{
    /// The one switch for every text that promises an effect (Tag menu, "no effect on notifications", the line under the subject).
    /// Off until mail notifications really follow the tags: turn it on in the PR that sends them to Notifications.
    public static readonly bool Live = false;

    /// Null for personal tags and for official tags Admin added: they have no effect on notifications.
    public static MailTagEffect? Of(MailTagDto tag)
    {
        if (tag.Id == MailOfficialTags.Urgent) return new("bell-ring", "Notifies recipients immediately", true);
        if (tag.Id == MailOfficialTags.Sign) return new("pen-line", "Notifies, and stays in Needs action until marked Done");
        if (tag.Id == MailOfficialTags.Kpi) return new("bell", "Shows a quiet pop-up, no sound");
        if (tag.Id == MailOfficialTags.Info) return new("inbox", "Goes to the list only, no pop-up");
        return null;
    }

    /// Several tags: the strongest one decides.
    public static MailTagEffect? Strongest(IEnumerable<MailTagDto> tags)
        => !Live ? null : MailOfficialTags.StrongestFirst(tags).Select(Of).FirstOrDefault(e => e is not null);
}
