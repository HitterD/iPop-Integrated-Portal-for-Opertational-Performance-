using IPop.Application.Projects;

namespace IPop.Web.Components.Projects;

/// Pure rules of the Form builder (theme D): the answer types, what each may fill, and how a question changes when its type or
/// "Fills" changes. The server re-checks everything on save and on submit (FormQuestionRules); this only offers what it accepts.
internal static class ProjectFormUi
{
    public static readonly (string Key, string Label, string Icon, bool IsNew)[] Types =
    [
        ("text", "Short text", "type", false), ("longtext", "Long text", "align-left", false), ("choice", "Choice", "list", false),
        ("date", "Date", "calendar", false), ("number", "Number", "hash", true), ("yesno", "Yes / no", "square-check", true), ("person", "Person", "user", true),
    ];

    public static readonly string[] DefaultPriorityChoices = ["Low", "Medium", "High"];

    public static string TypeName(string type) => Types.FirstOrDefault(t => t.Key == type).Label ?? "Short text";

    /// "Choice · 3", "Number · required" — the small line under a question's name.
    public static string TypeLabel(FormQuestionDto q) => (q.Type == "choice" ? $"Choice · {q.Options?.Count ?? 0}" : TypeName(q.Type)) + (q.Required ? " · required" : "");

    /// A choice with up to 4 options shows as buttons for the requester, more than that as a list.
    public static bool AsButtons(FormQuestionDto q) => q.Type == "choice" && q.Options is { Count: > 0 and <= 4 };

    /// The "Fills" list for a question: only columns the server will accept for its type.
    public static List<(string Value, string Label)> MapOptions(FormQuestionDto q, IReadOnlyList<ProjectFieldDto> fields)
    {
        var byId = fields.ToDictionary(f => f.Id, f => f.Type);
        var list = new List<(string, string)>();
        void Add(string maps, string label)
        {
            // "Priority" is offered for every Choice question: picking it sets suitable choices (see ChangeMap).
            var options = maps == "priority" ? DefaultPriorityChoices : q.Options;
            if (FormQuestionRules.CheckMapping(q.Type, maps, options, byId) is null) list.Add((maps, label));
        }
        Add("title", "Task name"); Add("description", "Description"); Add("dueDate", "Due date"); Add("priority", "Priority"); Add("owner", "Owner");
        foreach (var f in fields) Add("field:" + f.Id, f.Name);
        list.Add(("none", "Nothing (note only)"));
        return list;
    }

    public static string MapLabel(string maps, IReadOnlyList<ProjectFieldDto> fields) => maps switch
    {
        "title" => "Task name", "description" => "Description", "dueDate" => "Due", "priority" => "Priority", "owner" => "Owner", "none" => "nothing",
        _ when maps.StartsWith("field:") => fields.FirstOrDefault(f => "field:" + f.Id == maps)?.Name ?? "a column",
        _ => maps,
    };

    /// A new answer type: Choice gets starter options, and a column that no longer fits falls back to "nothing".
    public static FormQuestionDto ChangeType(FormQuestionDto q, string type, IReadOnlyList<ProjectFieldDto> fields)
    {
        var options = type == "choice" ? (q.Options is { Count: > 0 } ? q.Options : ["Option 1", "Option 2"]) : null;
        var next = q with { Type = type, Options = options };
        var byId = fields.ToDictionary(f => f.Id, f => f.Type);
        return FormQuestionRules.CheckMapping(type, next.MapsTo, options, byId) is null ? next : next with { MapsTo = "none" };
    }

    /// A new "Fills" column. Priority needs choices that are priorities, so unsuitable ones are replaced by Low / Medium / High.
    public static FormQuestionDto ChangeMap(FormQuestionDto q, string maps) =>
        maps == "priority" && !FormQuestionRules.IsPriorityList(q.Options) ? q with { MapsTo = maps, Options = DefaultPriorityChoices } : q with { MapsTo = maps };

    /// Titles, descriptions, due dates, priorities and owners can be filled by one question each.
    public static bool IsSingleUse(string maps) => maps is "title" or "description" or "dueDate" or "priority" or "owner";
}
