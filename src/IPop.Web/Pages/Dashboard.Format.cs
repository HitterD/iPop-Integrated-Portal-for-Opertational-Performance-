namespace IPop.Web.Pages;

/// Dashboard wording: times, labels and the greeting line. Pure functions of the payload.
public partial class Dashboard
{
    private static DateTime Local(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    private static string AgendaTime(AgendaDto a) =>
        a.AllDay ? (a.Overdue ? "Overdue" : "All day")
        : a.StartAt is { } s ? Local(s).ToString("HH:mm") : "";

    private static string AgendaSub(AgendaDto a) =>
        a.Kind != "task" && a.StartAt is { } s && a.EndAt is { } e
            ? $"{Local(s):HH:mm} – {Local(e):HH:mm} · {a.Sub}"
            : a.Sub;

    private static string AgendaModule(AgendaDto a) => a.Source switch
    {
        "mail" => "m-mail", "news" => "m-news", "tickets" => "m-tickets", "projects" => "m-project",
        "chat" => "m-chat", _ => a.Kind == "meeting" ? "m-meeting" : "m-calendar",
    };

    // The hero card: the meeting in progress or the next one to start today.
    private AgendaDto? NextMeeting() =>
        data?.Agenda.FirstOrDefault(a => a.Kind == "meeting" && !a.Ended && a.StartAt is not null);

    private static string StartsIn(AgendaDto a)
    {
        var mins = (int)Math.Round((a.StartAt!.Value - DateTime.UtcNow).TotalMinutes);
        return mins <= 0 ? "Happening now"
            : mins < 60 ? $"Starts in {mins} min"
            : $"Starts in {mins / 60} h {(mins % 60 > 0 ? $"{mins % 60} min" : "")}".TrimEnd();
    }

    // "You have 2 meetings left today, 3 tasks due and 4 things that need your attention."
    private string Summary()
    {
        if (data is null) return "";
        static string N(int n, string one, string many) => $"<b>{n} {(n == 1 ? one : many)}</b>";
        var meetings = data.Agenda.Count(a => a.Kind is "meeting" or "event" && !a.Ended);
        var due = data.Agenda.Count(a => a.Kind == "task");
        var att = data.Attention.Count;
        var parts = new List<string>();
        if (meetings > 0) parts.Add(N(meetings, "meeting", "meetings") + " left today");
        if (due > 0) parts.Add(N(due, "task", "tasks") + " due");
        if (att > 0) parts.Add(N(att, "thing", "things") + (att == 1 ? " that needs" : " that need") + " your attention");
        if (parts.Count == 0) return "Nothing urgent. Enjoy a calm day.";
        var text = parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
        return $"You have {text}.";
    }

    private static string DueClass(TaskDto t) =>
        t.Overdue ? "late" : t.DueDate?.Date == DateTime.Today ? "today" : "soon";

    private static string DueLabel(TaskDto t)
    {
        if (t.DueDate is not { } d) return "No date";
        var days = (DateTime.Today - d.Date).Days;
        if (t.Overdue) return days <= 0 ? "Overdue" : $"{days}d late";
        if (days == 0) return "Today";
        if (days == -1) return "Tomorrow";
        return days > -7 ? d.ToString("ddd") : d.ToString("d MMM");
    }

    private static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24 && Local(utc).Date == DateTime.Today) return $"{(int)span.TotalHours}h ago";
        return When(utc) is var w && w == "Yesterday" ? "yesterday" : Local(utc).ToString("d MMM");
    }

    private static string PresenceLabel(string s) => s switch
    {
        "on" => "Online",
        "away" => "Away",
        "busy" => "Busy",
        "leave" => "On leave",
        _ => s,
    };

    private static string TransferTitle(TransferDto op)
    {
        var verb = op.Kind switch { "move" => "Moving", "delete" => "Deleting", _ => "Copying" };
        var files = $"{op.TotalFiles} {(op.TotalFiles == 1 ? "file" : "files")}";
        var dest = op.Kind == "delete" || string.IsNullOrEmpty(op.DestDir) ? "" : $" to {op.DestDir}";
        return op.Status switch
        {
            "Completed" => $"{(op.Kind == "move" ? "Moved" : op.Kind == "delete" ? "Deleted" : "Copied")} {files}{dest}",
            "CompletedWithErrors" => $"{op.FailedFiles} of {files} failed{dest}",
            "Failed" => $"Transfer failed{dest}",
            _ => $"{verb} {files}{dest}",
        };
    }

    private static string TransferSub(TransferDto op, int pct) => op.Status switch
    {
        "Queued" => $"{op.Server} · waiting to start",
        "Running" => $"{op.Server} · {pct}% · {op.CompletedFiles} of {op.TotalFiles} done",
        _ => $"{op.Server} · {(op.FinishedAt is { } f ? Ago(f) : "")}",
    };

    private static string When(DateTime utc)
    {
        var l = Local(utc);
        return l.Date == DateTime.Today ? l.ToString("HH:mm")
            : l.Date == DateTime.Today.AddDays(-1) ? "Yesterday"
            : l.ToString("d MMM");
    }

    private static string StatusLabel(string s) => s switch
    {
        "planning" => "Planning",
        "active" => "Active",
        "on_hold" or "on-hold" => "On hold",
        _ => string.IsNullOrEmpty(s) ? "" : char.ToUpperInvariant(s[0]) + s[1..],
    };

    private static string Initials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 1 ? parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant()
            : $"{parts[0][0]}{parts[^1][0]}".ToUpperInvariant();
    }
}
