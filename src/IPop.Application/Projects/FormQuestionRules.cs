namespace IPop.Application.Projects;

/// Which answer types a request form has and which task column each may fill. Shared by the server (it checks every save
/// and every submit) and the form builder (it only offers what the server will accept).
public static class FormQuestionRules
{
    public static readonly string[] QuestionTypes = ["text", "longtext", "choice", "date", "number", "yesno", "person"];
    /// What a Priority question may offer as choices (case does not matter); the task stores the lower-case word.
    public static readonly string[] Priorities = ["urgent", "high", "medium", "normal", "low"];

    public static bool IsPriorityList(IEnumerable<string>? options) =>
        options is not null && options.Any() && options.All(o => Priorities.Contains(o.Trim().ToLowerInvariant()));

    /// Null when answer type <paramref name="type"/> may fill <paramref name="maps"/>, else "invalid_mapping".
    /// <paramref name="fields"/> = the project's custom columns (id, type).
    public static string? CheckMapping(string type, string maps, IReadOnlyList<string>? options, IReadOnlyDictionary<Guid, string> fields)
    {
        const string bad = "invalid_mapping";
        if (maps.StartsWith("field:", StringComparison.Ordinal))
        {
            if (!Guid.TryParse(maps[6..], out var fid) || !fields.TryGetValue(fid, out var fieldType)) return bad;
            return FieldAccepts(fieldType, type) ? null : bad;
        }
        return maps switch
        {
            "none" or "description" => null,
            "title" => type is "text" or "longtext" ? null : bad,
            "dueDate" => type == "date" ? null : bad,
            "priority" => type == "choice" && IsPriorityList(options) ? null : bad,
            "owner" => type == "person" ? null : bad,
            _ => bad,
        };
    }

    /// The three newer answer types are strict about the column they fill; the four older ones keep the loose rules they always had
    /// (a value that does not fit the column is simply not stored).
    public static bool FieldAccepts(string fieldType, string type) => type switch
    {
        "number" => fieldType is "Number" or "Text",
        "yesno" => fieldType is "Checkbox" or "Text",
        "person" => fieldType == "Person",
        _ => true,
    };
}
