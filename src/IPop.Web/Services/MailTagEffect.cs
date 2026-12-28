using IPop.Application.Mail;

namespace IPop.Web.Services;

/// What picking an official tag does for the recipients, in one short line (Tag menu and the line under the subject).
public sealed record MailTagEffect(string Icon, string Text, bool Hot = false)
{
    /// The one switch for every text that promises an effect (Tag menu, "no effect on notifications", the line under the subject).
    /// The texts say what the server does (NotificationQuiet, NotificationEffects, MailService.Needs) and no more: URGENT is held
    /// back in quiet hours and Busy, so not "immediately"; KPI is sent with sound "none", which iPop in the
    /// browser follows, but the Windows Notifier and the Android app still play one, so not "no sound".
    public static readonly bool Live = true;

    /// Null for personal tags and for official tags Admin added: they have no effect on notifications.
    public static MailTagEffect? Of(MailTagDto tag)
    {
        if (tag.Id == MailOfficialTags.Urgent) return new("bell-ring", "Notifies, and stays in Needs action until replied to or marked Done", true);
        if (tag.Id == MailOfficialTags.Sign) return new("pen-line", "Notifies, and stays in Needs action until marked Done");
        if (tag.Id == MailOfficialTags.Kpi) return new("bell", "Shows a normal pop-up");
        if (tag.Id == MailOfficialTags.Info) return new("inbox", "Goes to the list only, no pop-up");
        return null;
    }

    /// Several tags: the strongest one decides. With SIGN next to URGENT a reply is not enough, only Done.
    public static MailTagEffect? Strongest(IEnumerable<MailTagDto> tags)
    {
        if (!Live) return null;
        var all = MailOfficialTags.StrongestFirst(tags).ToList();
        var first = all.Select(Of).FirstOrDefault(e => e is not null);
        return first is { Hot: true } && all.FirstOrDefault(t => t.Id == MailOfficialTags.Sign) is { } sign ? first with { Text = Of(sign)!.Text } : first;
    }
}
