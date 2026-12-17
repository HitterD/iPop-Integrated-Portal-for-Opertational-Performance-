using System.Text.RegularExpressions;
using IPop.Application.Links;

namespace IPop.Application.Chat.Mentions;

/// A room member the legacy "@Full Name" text may refer to. Nik may be empty (non-admin clients no longer receive it).
public readonly record struct LegacyMention(string Nik, string Name, Guid UserId);

public static class MentionRenderer
{
    // Legacy plain-text "@word" (pre-token messages). The look-behind skips e-mail addresses.
    private static readonly Regex LegacyRx = new(@"(?<![\w.@])@\w+", RegexOptions.Compiled);

    public static string ToHtml(string content, IMentionDirectory directory, bool isGroupRoom)
        => ToHtml(content, directory, isGroupRoom, null, null);

    /// <param name="currentUserNik">Viewer's own NIK (old clients): their own mentions get the "me" class.</param>
    /// <param name="legacyMembers">Room members. Legacy "@Full Name" text that
    /// matches one exactly is highlighted as one clickable unit instead of just the first word.</param>
    /// <param name="currentUserId">Viewer's user id (item 237): the "me" class matches on it too. Spans carry data-userid.</param>
    public static string ToHtml(string content, IMentionDirectory directory, bool isGroupRoom,
        string? currentUserNik, IReadOnlyList<LegacyMention>? legacyMembers, Guid? currentUserId = null)
    {
        var legacyRx = BuildLegacyRx(legacyMembers, out var byName);
        var segs = MentionParser.Parse(content);
        var sb = new System.Text.StringBuilder();
        foreach (var seg in segs)
        {
            switch (seg)
            {
                case MentionSegment.Text t:
                    AppendText(sb, t.Value, legacyRx, byName, currentUserNik, currentUserId);
                    break;
                case MentionSegment.User u:
                    var escName = Escape(u.Name);
                    // Resolved in groups and DMs alike; unknown/left users render muted.
                    if (!directory.TryResolve(u.UserId, out var nik, out _, out var active) || !active)
                        sb.Append($"<span class=\"mention inactive\">@{escName}</span>");
                    else
                        sb.Append(UserSpan(nik, u.UserId, "@" + escName, IsMe(nik, u.UserId, currentUserNik, currentUserId), legacy: false));
                    break;
                case MentionSegment.All:
                    sb.Append("<span class=\"mention mention-all-tag\" title=\"Everyone in this group\">@all</span>");
                    break;
                case MentionSegment.Project p:
                    var escProj = Escape(p.Name);
                    sb.Append($"<span class=\"mention project-chip\" data-project-id=\"{p.ProjectId:D}\" style=\"cursor:pointer\" title=\"Jump to project\">📁 {escProj}</span>");
                    break;
                case MentionSegment.Task t:
                    var escTask = Escape(t.Title);
                    sb.Append($"<span class=\"mention task-chip\" data-task-id=\"{t.TaskId:D}\" style=\"cursor:pointer\" title=\"Jump to task\">✅ {escTask}</span>");
                    break;
            }
        }
        return sb.ToString();
    }

    /// Plain text run: links are found on the RAW text (before escaping), then every piece is
    /// escaped on its own. Non-link pieces keep legacy "@word" highlighting.
    private static void AppendText(System.Text.StringBuilder sb, string raw, Regex? legacyRx,
        Dictionary<string, LegacyMention> byName, string? me, Guid? meId)
    {
        var at = 0;
        foreach (var link in LinkDetector.Find(raw))
        {
            if (link.Start < at) continue;
            var anchor = LinkAnchor(link);
            if (anchor is null) continue; // left as text in the next gap
            if (link.Start > at) sb.Append(RenderLegacy(Escape(raw[at..link.Start]), legacyRx, byName, me, meId));
            sb.Append(anchor);
            at = link.Start + link.Length;
        }
        if (at < raw.Length) sb.Append(RenderLegacy(Escape(raw[at..]), legacyRx, byName, me, meId));
    }

    /// Absolute http(s) URL of the first web link in a message's plain text (mention tokens are
    /// skipped), or null. Drives the one link-preview card per message.
    public static string? FirstWebLink(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        foreach (var seg in MentionParser.Parse(content))
        {
            if (seg is not MentionSegment.Text t) continue;
            foreach (var link in LinkDetector.Find(t.Value))
                if (link.Kind == LinkKind.Web && LinkAnchor(link) is not null) return link.Href;
        }
        return null;
    }

    /// Escaped anchor for a detected link, or null when its target is not one we ever emit
    /// (only http(s) and mailto hrefs; UNC paths use href="#" + data-unc for the click handler).
    public static string? LinkAnchor(LinkSpan link)
    {
        var display = Escape(link.Display);
        switch (link.Kind)
        {
            case LinkKind.Web:
                if (!link.Href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !link.Href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
                var href = Escape(link.Href);
                return $"<a class=\"msg-link\" href=\"{href}\" target=\"_blank\" rel=\"noopener noreferrer\" title=\"{href}\">{display}</a>";
            case LinkKind.Email:
                if (!link.Href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return null;
                var addr = link.Href["mailto:".Length..];
                return $"<a class=\"msg-link\" href=\"{Escape(link.Href)}\" data-mailto=\"{Escape(addr)}\" title=\"Write to {Escape(addr)}\">{display}</a>";
            case LinkKind.Unc:
                var path = Escape(link.Href);
                return $"<a class=\"msg-link unc-link\" href=\"#\" data-unc=\"{path}\" title=\"{path}\">{display}</a>";
            default:
                return null;
        }
    }

    private static bool IsMe(string nik, Guid userId, string? me, Guid? meId)
        => (meId is { } id && id != Guid.Empty && id == userId)
           || (!string.IsNullOrEmpty(me) && !string.IsNullOrEmpty(nik) && string.Equals(nik, me, StringComparison.OrdinalIgnoreCase));

    /// data-userid is the key clients use (profile click, me); data-nik is only written while the member list still carries a NIK.
    private static string UserSpan(string nik, Guid userId, string escapedLabel, bool me, bool legacy)
        => $"<span class=\"mention user-mention{(legacy ? " legacy" : "")}{(me ? " me" : "")}\"{(string.IsNullOrEmpty(nik) ? "" : $" data-nik=\"{Escape(nik)}\"")} data-userid=\"{userId:D}\" role=\"button\" tabindex=\"0\" title=\"View profile\">{escapedLabel}</span>";

    private static Regex? BuildLegacyRx(IReadOnlyList<LegacyMention>? members, out Dictionary<string, LegacyMention> byName)
    {
        byName = new Dictionary<string, LegacyMention>(StringComparer.OrdinalIgnoreCase);
        if (members is null || members.Count == 0) return null;
        foreach (var m in members)
        {
            if (string.IsNullOrWhiteSpace(m.Name) || m.UserId == Guid.Empty) continue;
            byName.TryAdd(Escape(m.Name.Trim()), m);
        }
        if (byName.Count == 0) return null;
        // Longest first so "@Ann Lee" beats "@Ann".
        var alternation = string.Join("|", byName.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
        return new Regex($@"(?<![\w.@])@(?:(?<name>{alternation})(?![\w])|\w+)", RegexOptions.IgnoreCase);
    }

    private static string RenderLegacy(string escaped, Regex? namesRx, Dictionary<string, LegacyMention> byName, string? me, Guid? meId)
    {
        if (namesRx is null)
            return LegacyRx.Replace(escaped, m => $"<span class=\"mention legacy\">{m.Value}</span>");
        return namesRx.Replace(escaped, m =>
        {
            var g = m.Groups["name"];
            if (g.Success && byName.TryGetValue(g.Value, out var who))
                return UserSpan(who.Nik, who.UserId, m.Value, IsMe(who.Nik, who.UserId, me, meId), legacy: true);
            return $"<span class=\"mention legacy\">{m.Value}</span>";
        });
    }

    private static string Escape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&#39;");
}
