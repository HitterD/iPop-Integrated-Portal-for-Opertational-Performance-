using System.Text.Json;
using System.Text.RegularExpressions;

namespace IPop.Infrastructure.Projects;

/// What a saved view may keep (theme D2). The page sends its state as JSON; the server keeps only the keys it knows, with sane
/// types and sizes, so a saved view can never carry anything else. Filters: tab, priority, status, search, myTasks, overdue,
/// groupId, assigneeId. Table columns: cols {order, hidden, widths}. Folded groups: collapsed {table, gantt, done}. Gantt zoom.
internal static partial class ProjectViewStateRules
{
    /// The stored state fits the saved column (varchar 2000); a bigger one is refused, never cut.
    public const int MaxStoredLength = 2000;
    public const int MaxRawLength = 8000;
    private const int MaxKeys = 30, MaxGroups = 20;

    [GeneratedRegex(@"^(task|owner|status|due|timeline|priority|progress|f-[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$")]
    private static partial Regex ColumnKey();

    private static readonly string[] Zooms = ["Day", "Week", "Month"];

    /// (cleaned JSON, null) or (null, "invalid_state" | "state_too_large").
    public static (string? State, string? Error) Clean(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, "invalid_state");
        if (json.Length > MaxRawLength) return (null, "state_too_large");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return (null, "invalid_state"); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, "invalid_state");
            var clean = new Dictionary<string, object?>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "status" when p.Value.ValueKind == JsonValueKind.String:
                        // The page sends the id of a status option (a Guid) or a stage word (todo, doing, review, done).
                        var st = p.Value.GetString()!.Trim();
                        if (Guid.TryParse(st, out var statusId)) clean[p.Name] = statusId.ToString();
                        else if (st.Length is > 0 and <= 20 && st.All(char.IsAsciiLetterOrDigit)) clean[p.Name] = st;
                        break;
                    case "tab" or "priority" when p.Value.ValueKind == JsonValueKind.String:
                        var s = p.Value.GetString()!.Trim();
                        if (s.Length is > 0 and <= 20 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) clean[p.Name] = s;
                        break;
                    case "search" when p.Value.ValueKind == JsonValueKind.String:
                        var q = p.Value.GetString()!.Trim();
                        if (q.Length > 0) clean[p.Name] = q.Length > 100 ? q[..100] : q;
                        break;
                    case "myTasks" or "overdue" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        clean[p.Name] = p.Value.GetBoolean();
                        break;
                    case "groupId" or "assigneeId" when p.Value.ValueKind == JsonValueKind.String && Guid.TryParse(p.Value.GetString(), out var g):
                        clean[p.Name] = g.ToString();
                        break;
                    case "zoom" when p.Value.ValueKind == JsonValueKind.String && Zooms.Contains(p.Value.GetString()):
                        clean[p.Name] = p.Value.GetString();
                        break;
                    case "cols" when p.Value.ValueKind == JsonValueKind.Object:
                        if (CleanColumns(p.Value) is { } cols) clean[p.Name] = cols;
                        break;
                    case "collapsed" when p.Value.ValueKind == JsonValueKind.Object:
                        if (CleanCollapsed(p.Value) is { } folded) clean[p.Name] = folded;
                        break;
                }
            }
            var result = JsonSerializer.Serialize(clean);
            return result.Length > MaxStoredLength ? (null, "state_too_large") : (result, null);
        }
    }

    private static List<string> Keys(JsonElement array) =>
        array.ValueKind != JsonValueKind.Array ? [] : array.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String && ColumnKey().IsMatch(e.GetString()!)).Select(e => e.GetString()!.ToLowerInvariant()).Distinct().Take(MaxKeys).ToList();

    private static Dictionary<string, object>? CleanColumns(JsonElement cols)
    {
        var result = new Dictionary<string, object> { ["v"] = 2 };
        if (cols.TryGetProperty("order", out var order)) result["order"] = Keys(order);
        if (cols.TryGetProperty("hidden", out var hidden)) result["hidden"] = Keys(hidden).Where(k => k is not ("task" or "status")).ToList();
        if (cols.TryGetProperty("widths", out var widths) && widths.ValueKind == JsonValueKind.Object)
            result["widths"] = widths.EnumerateObject().Where(w => ColumnKey().IsMatch(w.Name) && w.Value.ValueKind == JsonValueKind.Number && w.Value.TryGetInt32(out _))
                .Take(MaxKeys).ToDictionary(w => w.Name.ToLowerInvariant(), w => Math.Clamp(w.Value.GetInt32(), 60, 600));
        return result.Count > 1 ? result : null;
    }

    private static Dictionary<string, object>? CleanCollapsed(JsonElement folded)
    {
        var result = new Dictionary<string, object>();
        foreach (var surface in new[] { "table", "gantt" })
            if (folded.TryGetProperty(surface, out var ids) && ids.ValueKind == JsonValueKind.Array)
                result[surface] = ids.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String && Guid.TryParse(e.GetString(), out _))
                    .Select(e => Guid.Parse(e.GetString()!).ToString()).Distinct().Take(MaxGroups).ToList();
        if (folded.TryGetProperty("done", out var done) && done.ValueKind is JsonValueKind.True or JsonValueKind.False) result["done"] = done.GetBoolean();
        return result.Count > 0 ? result : null;
    }
}
