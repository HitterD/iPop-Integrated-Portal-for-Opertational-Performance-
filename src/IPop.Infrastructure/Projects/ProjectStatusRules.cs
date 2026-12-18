using System.Text.RegularExpressions;
using IPop.Application.Projects;

namespace IPop.Infrastructure.Projects;

/// The status-list rules shared by PUT /statuses and the status sets: 1..MaxOptions rows, a name of 1..40
/// characters, a #rrggbb colour, a known stage, unique names, at least one todo and one done.
public static partial class ProjectStatusRules
{
    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();

    public sealed record Row(Guid? Id, string Label, string Color, string Stage);

    /// Normalised rows (trimmed, lower-case colour and stage) or an error code.
    public static (IReadOnlyList<Row>? Rows, string? Error) Validate(IReadOnlyList<SaveStatusOptionRequest>? submitted)
    {
        submitted ??= [];
        if (submitted.Count > ProjectStatusDefaults.MaxOptions) return (null, "too_many");
        var rows = new List<Row>();
        foreach (var o in submitted)
        {
            var label = o?.Label?.Trim() ?? "";
            if (label.Length is 0 or > ProjectStatusDefaults.MaxLabelLength) return (null, "invalid_label");
            var color = o!.Color?.Trim() ?? "";
            if (!HexColor().IsMatch(color)) return (null, "invalid_color");
            var stage = o.Stage?.Trim().ToLowerInvariant() ?? "";
            if (!ProjectStatusDefaults.Stages.Contains(stage)) return (null, "invalid_stage");
            rows.Add(new Row(o.Id, label, color.ToLowerInvariant(), stage));
        }
        if (rows.Select(r => r.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count) return (null, "duplicate_label");
        if (!rows.Any(r => r.Stage == "todo") || !rows.Any(r => r.Stage == "done")) return (null, "stage_required");
        return (rows, null);
    }
}
