using IPop.Application.Mail;

namespace IPop.Web.Services;

/// The composer keeps the subject as plain text plus the picked tags; the tags are written in front of it only
/// when the mail is saved or sent ("[KPI] Q4 targets"). The server never rewrites a subject, so what is built here
/// is exactly what the readers get.
public static class MailSubjectPrefix
{
    /// "[KPI][SIGN] text"; a tag-only subject is just the tags.
    public static string Build(IEnumerable<MailTagDto> tags, string? text)
    {
        var prefix = string.Concat(tags.Select(t => $"[{t.Name}]"));
        var body = (text ?? "").TrimStart();
        if (prefix.Length == 0) return text ?? "";
        return body.Length == 0 ? prefix : $"{prefix} {body}";
    }

    /// A template's subject for a blank subject field: its personal tags join the tags already picked (never twice, never more than
    /// the chip limit) and an official tag that is already picked is not written twice. An official tag nobody picked stays
    /// text: only the Tag menu makes a mail officially KPI or URGENT.
    public static (List<MailTagDto> Tags, string Text) FromTemplate(IReadOnlyCollection<MailTagDto> picked, string? templateSubject, IReadOnlyDictionary<string, MailTagDto> known)
    {
        var tags = picked.ToList();
        var (fromTemplate, text) = Split(templateSubject, known, picked.Where(t => t.IsOfficial).Select(t => t.Id).ToList());
        foreach (var t in fromTemplate)
            if (tags.Count < MailSubjectTags.MaxChips && tags.All(x => x.Id != t.Id)) tags.Add(t);
        return (tags, text);
    }

    /// Splits a stored subject back into tags + text. <paramref name="officialIds"/> are the official tags stored with the draft: a
    /// typed "[URGENT]" is not among them and stays text. Only a subject that STARTS with a tag is split; "Re: [KPI] x" stays
    /// exactly as it is so a reply is never reordered.
    public static (List<MailTagDto> Tags, string Text) Split(string? subject, IReadOnlyDictionary<string, MailTagDto> known, IReadOnlyCollection<Guid> officialIds)
    {
        var parsed = MailSubjectTags.SplitLeading(subject, known, t => !t.IsOfficial || officialIds.Contains(t.Id));
        return (parsed.Tags.ToList(), parsed.Text);
    }
}
