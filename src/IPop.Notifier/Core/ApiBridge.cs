using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IPop.Notifier.Core;

/// The pages ask the app to call iPop for them (they never hold the token). Only these routes are allowed, so a
/// page — which shows mail HTML and other people's text — can never reach anything else with the person's account.
public static partial class ApiBridge
{
    private const string G = "[0-9a-fA-F-]{36}";
    private static readonly (string Method, Regex Path)[] Allowed =
    [
        ("GET", R($"^api/mail/{G}$")),
        ("GET", R($"^api/tickets/{G}$")),
        ("GET", R($"^api/tickets/{G}/messages(\\?peek=1)?$")),
        ("POST", R($"^api/tickets/{G}/reply$")),
        // v5 Inbox reading pane: ticket facts + latest comment (the server answers only people who may see it).
        ("GET", R($"^api/idesk/tickets/{G}$")),
        // v5 popup: Approve / Reject when the server says this approval can be decided in iPop (News only for now).
        ("GET", R($"^api/notifier/approvals/{G}$")),
        ("POST", R($"^api/notifier/approvals/{G}/decision$")),
        ("GET", R($"^api/meetings/{G}$")),
        ("GET", R($"^api/calendar/events/{G}$")),
        ("GET", R($"^api/news/{G}$")),
        ("GET", R($"^api/news/composer/posts/{G}/media$")),
        ("GET", R($"^api/projects/tasks/{G}$")),
        ("GET", R($"^api/notes/{G}/threads$")),
        // 1.5.1 maximized popup (full layout per source): the task's comments and its subtasks (= the checklist), and
        // the chat room (name, members, presence) — all read-only, the same rows the iPop page of that item shows.
        ("GET", R($"^api/projects/tasks/{G}/comments$")),
        ("GET", R($"^api/projects/{G}/tasks\\?parentId={G}$")),
        ("GET", R($"^api/chat/rooms/{G}$")),
        ("GET", R($"^api/chat/rooms/{G}/messages\\?page=1&pageSize=\\d+$")),
        // BIGIS #162 chat popup: the room list (unread count per chat, 100 a page: direct + groups) and "Mark as read" on the chat itself.
        ("GET", R("^api/chat/rooms\\?tab=(direct|groups)&page=1&pageSize=\\d+$")),
        ("POST", R($"^api/chat/rooms/{G}/read$")),
        ("POST", R($"^api/chat/rooms/{G}/mute$")), // Snooze on a chat popup: mute the room for 1 hour
        ("GET", R("^api/notifications/v1/inbox\\?[a-zA-Z0-9=&,]*$")), // "," = tag=urgent,sign
        // Stage 3 Inbox: Done / Undo on a whole group, and the account's tag filter.
        ("POST", R("^api/notifications/v1/groups/actions$")),
        ("GET", R("^api/notifications/v1/preferences/focus$")),
        ("PUT", R("^api/notifications/v1/preferences/focus$")),
        ("GET", R("^api/notifications/v1/unread-count$")),
        ("GET", R("^api/notifier/devices(\\?q=[^&]{0,80})?$")),
        ("GET", R("^api/notifier/me$")),
        // 1.5.0 priority inbox: my leaders + VIPs, and the VIP picker (q is plain text, ≤ 80 characters).
        ("GET", R("^api/notifier/leaders$")),
        ("GET", R("^api/notifier/people\\?q=[^&]{1,80}$")),
        ("GET", R($"^api/notifier/remote/sessions/{G}/join$")),
        ("GET", R($"^api/notifier/remote/sessions/{G}$")),
        ("GET", R("^api/notifier/remote/media$")),
        ("GET", R($"^api/notifier/remote/log(\\?(deviceId={G}|scope=mine))?$")),
        ("POST", R("^api/notifier/remote/sessions$")),
        ("POST", R($"^api/notifier/remote/sessions/{G}/(end|answer)$")),
        ("PUT", R($"^api/notifier/remote/devices/{G}/unattended$")),
        // 1.8.0 Remote window (address book) + the Admin's unattended password (hash kept on the server only).
        ("GET", R("^api/notifier/remote/book$")),
        ("PUT", R($"^api/notifier/remote/machines/{G}/favourite$")),
        ("PUT", R($"^api/notifier/remote/machines/{G}/password$")),
        ("DELETE", R($"^api/notifier/remote/machines/{G}/password$")),
        // BIGIS #8 v3: history, company policy (Admins save it; the server checks), per-PC Admin settings, unlock.
        ("GET", R("^api/notifier/remote/history$")),
        ("GET", R("^api/notifier/remote/policy$")),
        ("PUT", R("^api/notifier/remote/policy$")),
        ("PUT", R($"^api/notifier/remote/machines/{G}/settings$")),
        ("POST", R($"^api/notifier/remote/machines/{G}/unlock$")),
        ("GET", R("^api/me/ui-prefs/remote$")),
        ("PUT", R("^api/me/ui-prefs/remote$")),
        ("POST", R("^api/mail/send$")),
        ("POST", R($"^api/mail/{G}/read$")),
        ("POST", R($"^api/meetings/{G}/rsvp$")),
        ("POST", R($"^api/news/{G}/acknowledge(\\?contentVersion=\\d+)?$")),
        ("POST", R($"^api/projects/tasks/{G}/comments$")),
        ("POST", R($"^api/projects/tasks/{G}/move$")),
        ("POST", R($"^api/notes/{G}/threads/{G}/replies$")),
        ("POST", R($"^api/chat/rooms/{G}/messages$")),
        ("POST", R($"^api/notifications/v1/notifications/{G}/(read|unread|snooze|unsnooze|acknowledge)$")),
        ("POST", R("^api/notifications/v1/inbox/read-all$")),
        // Many at once (a thread, Mark all read on a filtered view): one call instead of one per notification.
        ("POST", R("^api/notifications/v1/notifications/bulk-read$")),
        ("POST", R("^api/notifications/v1/read-by-target$")),
    ];

    /// Images the pages may show (downloaded with the token, handed back as data: URLs).
    private static readonly Regex[] Images =
    [
        R($"^api/attachments/{G}$"),
        R($"^api/mail/attachments/{G}/(thumbnail|download\\?inline=true)$"),
        R($"^api/chat/attachments/{G}/thumbnail$"),
        R($"^api/photos/{G}(/large)?$"),
        R($"^api/news/composer/media/{G}\\?t=[A-Za-z0-9_\\-]+$"),
    ];

    /// Files the app may download for a page (Download, Preview, Open in app — 1.5.0). The bytes never reach the page
    /// as such: they are saved to Downloads or the viewer's media cache by the app. iDesk ticket attachments are not
    /// here: iPop only knows their names (TicketAttachmentDto / TicketMessageDto carry no id or route).
    private static readonly Regex[] Downloads =
    [
        R($"^api/mail/attachments/{G}/download$"),
        R($"^api/chat/attachments/{G}/download$"),
        R($"^api/attachments/{G}$"),
        R(@"^api/notifier/remote/history\?csv=true$"),
    ];

    public static bool IsDownload(string path) => Downloads.Any(r => r.IsMatch(path));

    private static Regex R(string p) => new(p, RegexOptions.CultureInvariant);

    public static bool IsAllowed(string method, string path) =>
        Allowed.Any(a => a.Method == method && a.Path.IsMatch(path));

    public static bool IsImage(string path) => Images.Any(r => r.IsMatch(path));

    public static async Task<object> CallAsync(IPopClient api, JsonNode msg)
    {
        var id = msg["id"]?.GetValue<int>() ?? 0;
        var method = (msg["method"]?.GetValue<string>() ?? "GET").ToUpperInvariant();
        var path = (msg["path"]?.GetValue<string>() ?? "").TrimStart('/');
        if (!IsAllowed(method, path)) return new { type = "apiResult", id, status = 403, json = (JsonNode?)null };
        try
        {
            var body = msg["body"];
            using var res = await api.SendAsync(new HttpMethod(method), path, body is null ? null : (object)body);
            var text = await res.Content.ReadAsStringAsync();
            JsonNode? json = null;
            try { json = text.Length > 0 ? JsonNode.Parse(text) : null; } catch { }
            return new { type = "apiResult", id, status = (int)res.StatusCode, json };
        }
        catch
        {
            return new { type = "apiResult", id, status = 0, json = (JsonNode?)null };
        }
    }

    /// Images are kept light: anything above 4 MB isn't shown inline (the window offers "Show full message").
    public static async Task<object> ImageAsync(IPopClient api, JsonNode msg)
    {
        var id = msg["id"]?.GetValue<int>() ?? 0;
        var path = (msg["path"]?.GetValue<string>() ?? "").TrimStart('/');
        if (!IsImage(path)) return new { type = "imageResult", id, url = (string?)null };
        try
        {
            using var res = await api.SendAsync(HttpMethod.Get, path);
            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            if (!res.IsSuccessStatusCode || !type.StartsWith("image/") || res.Content.Headers.ContentLength > 4_000_000)
                return new { type = "imageResult", id, url = (string?)null };
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (bytes.Length > 4_000_000) return new { type = "imageResult", id, url = (string?)null };
            return new { type = "imageResult", id, url = $"data:{type};base64,{Convert.ToBase64String(bytes)}" };
        }
        catch { return new { type = "imageResult", id, url = (string?)null }; }
    }
}
