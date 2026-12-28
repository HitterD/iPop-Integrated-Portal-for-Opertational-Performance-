using IPop.Application.Projects;

namespace IPop.Web.Components.Projects;

/// Theme A: the three groups people see (Not started / In progress / Done) over the four stored stages.
/// Nothing is migrated: "review" shows as In progress with a "Needs check" flag (tasks there wait for
/// the verifier), so progress, late counts and reports keep reading the same four stages.
public static class ProjectStatusCategory
{
    public sealed record Info(string Key, string Label, string Hint, string DefaultStage);

    public static readonly IReadOnlyList<Info> All =
    [
        new("todo", "Not started", "Work has not begun. Counts as open.", "todo"),
        new("active", "In progress", "Someone is on it. Counts as open; late if past due.", "doing"),
        new("done", "Done", "Finished. Counts towards progress and closes reminders.", "done"),
    ];

    public static string KeyOf(string? stage) => stage switch { "todo" => "todo", "done" => "done", _ => "active" };

    public static Info Of(string? stage) => All.First(c => c.Key == KeyOf(stage));

    public static int Order(string? stage) => stage switch { "todo" => 0, "done" => 2, _ => 1 };

    /// The stored stage for a category: In progress is "doing", or "review" when the status needs a check.
    public static string StageFor(string categoryKey, bool needsCheck) => categoryKey switch
    {
        "todo" => "todo",
        "done" => "done",
        _ => needsCheck ? "review" : "doing",
    };

    /// Small line under a Board column name: the category (only when the name says something else)
    /// plus "Needs check" for the review stage. Null when there is nothing to add.
    public static string? Caption(ProjectStatusOptionDto o)
    {
        var cat = Of(o.Stage).Label;
        var text = string.Equals(o.Label.Trim(), cat, StringComparison.OrdinalIgnoreCase) ? null : cat;
        if (o.Stage == "review") text = text is null ? "Needs check" : text + " · Needs check";
        return text;
    }

    /// Where a new status of the category goes in an already ordered list: after the last status of the
    /// same or an earlier category, so Done stays at the right end of the Board.
    public static int InsertIndex(IReadOnlyList<ProjectStatusOptionDto> ordered, string categoryKey)
    {
        var rank = Order(All.First(c => c.Key == categoryKey).DefaultStage);
        var at = 0;
        for (var i = 0; i < ordered.Count; i++)
            if (Order(ordered[i].Stage) <= rank) at = i + 1;
        return at;
    }

    /// "New status", then "New status 2", "New status 3"... so a second Add never trips the duplicate-name rule.
    public static string UniqueLabel(IEnumerable<string> existing, string baseLabel)
    {
        var taken = existing.Select(l => l.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(baseLabel)) return baseLabel;
        for (var n = 2; ; n++)
        {
            var candidate = $"{baseLabel} {n}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    /// Server error codes of PUT /api/projects/{id}/statuses as a sentence.
    public static string FriendlyError(string body)
    {
        var code = body.Contains("duplicate_label") ? "duplicate_label"
            : body.Contains("invalid_label") ? "invalid_label"
            : body.Contains("invalid_color") ? "invalid_color"
            : body.Contains("invalid_stage") ? "invalid_stage"
            : body.Contains("stage_required") ? "stage_required"
            : body.Contains("too_many") ? "too_many"
            : body.Contains("reassign_required") ? "reassign_required"
            : body.Contains("invalid_status_option") ? "invalid_status_option"
            : body.Contains("forbidden") ? "forbidden" : "";
        return code switch
        {
            "duplicate_label" => "Two statuses have the same name. Give each one its own name.",
            "invalid_label" => $"A status name must be 1 to {ProjectStatusDefaults.MaxLabelLength} characters.",
            "invalid_color" => "That colour isn't allowed. Pick one from the palette.",
            "invalid_stage" => "Pick a group for every status.",
            "stage_required" => "Keep at least one “Not started” and one “Done” status.",
            "too_many" => $"A project can have at most {ProjectStatusDefaults.MaxOptions} statuses.",
            "reassign_required" => "Choose where the tasks of a deleted status should go.",
            "invalid_status_option" => "These statuses are out of date. Close this window and reopen it.",
            "forbidden" => "Only the project owner or a manager can change statuses.",
            _ => "Couldn't save the statuses. Try again.",
        };
    }
}
