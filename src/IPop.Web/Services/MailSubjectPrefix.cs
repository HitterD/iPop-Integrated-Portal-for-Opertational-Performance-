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

    /// A template's subject for a blank subject field: its leading tags join the tags already picked (never twice, never more
    /// than the chip limit) and only the plain text is left for the field, so "[KPI] Report" on top of a picked KPI chip is not
    /// "[KPI] [KPI] Report".
    public static (List<MailTagDto> Tags, string Text) FromTemplate(IEnumerable<MailTagDto> picked, string? templateSubject, Func<string?, TaggedSubject> parse)
    {
        var tags = picked.ToList();
        var (fromTemplate, text) = Split(templateSubject, parse);
        foreach (var t in fromTemplate)
            if (tags.Count < MailSubjectTags.MaxChips && tags.All(x => x.Id != t.Id)) tags.Add(t);
        return (tags, text);
    }

    /// Splits a stored subject back into tags + text. Only a subject that STARTS with a known tag is split;
    /// "Re: [KPI] x" and "Fwd: [KPI] x" stay exactly as they are so a reply is never reordered.
    public static (List<MailTagDto> Tags, string Text) Split(string? subject, Func<string?, TaggedSubject> parse)
    {
        var s = subject ?? "";
        if (!s.TrimStart().StartsWith('[')) return ([], s);
        var parsed = parse(s);
        return (parsed.Tags.ToList(), parsed.Text);
    }
}
