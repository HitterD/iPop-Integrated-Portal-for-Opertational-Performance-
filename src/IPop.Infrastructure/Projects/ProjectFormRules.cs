using System.Globalization;
using System.Text.RegularExpressions;
using IPop.Application.Projects;

namespace IPop.Infrastructure.Projects;

/// The rules of the request form, kept apart from the database code: which answer types exist, which column each type may
/// fill, and how one answer is checked and normalised. The server applies them on save and on submit, never the UI alone.
internal static partial class ProjectFormRules
{
    public const int MaxQuestions = 12;
    public static readonly string[] QuestionTypes = FormQuestionRules.QuestionTypes;

    [GeneratedRegex("^[a-z0-9_]{1,40}$")]
    private static partial Regex KeyPattern();

    /// Checks the questions of a form being saved. <paramref name="fields"/> = the project's custom columns (id, type).
    /// Returns the cleaned list, or the error code.
    public static (List<FormQuestionDto>? Clean, string? Error) CleanQuestions(IReadOnlyList<FormQuestionDto>? questions, IReadOnlyDictionary<Guid, string> fields)
    {
        questions ??= [];
        if (questions.Count > MaxQuestions) return (null, "too_many_questions");
        var clean = new List<FormQuestionDto>();
        foreach (var q in questions)
        {
            var key = q?.Key?.Trim() ?? "";
            if (!KeyPattern().IsMatch(key) || clean.Any(c => c.Key == key)) return (null, "invalid_key");
            var label = q!.Label?.Trim() ?? "";
            if (label.Length is 0 or > 120) return (null, "invalid_label");
            var type = q.Type?.Trim().ToLowerInvariant() ?? "";
            if (!QuestionTypes.Contains(type)) return (null, "invalid_type");
            List<string>? options = null;
            if (type == "choice")
            {
                options = (q.Options ?? []).Select(o => o?.Trim() ?? "").Where(o => o.Length > 0).Distinct().ToList();
                if (options.Count is 0 or > 20 || options.Any(o => o.Length > 100)) return (null, "invalid_options");
            }
            var maps = q.MapsTo?.Trim() ?? "none";
            if (FormQuestionRules.CheckMapping(type, maps, options, fields) is { } bad) return (null, bad);
            if (maps is "title" or "description" or "dueDate" or "priority" or "owner" && clean.Any(c => c.MapsTo == maps)) return (null, "duplicate_mapping");
            clean.Add(new FormQuestionDto(key, label, type, maps == "title" || q.Required, options, maps));
        }
        if (clean.Count(c => c.MapsTo == "title") != 1) return (null, "title_mapping_required");
        return (clean, null);
    }

    /// Checks one non-empty answer. Null = fine and <paramref name="value"/> holds the normalised text; else the error code.
    /// <paramref name="people"/> = the user ids a Person question may name.
    public static string? Normalize(FormQuestionDto q, string raw, IReadOnlySet<Guid> people, out string value)
    {
        value = raw;
        switch (q.Type)
        {
            case "choice":
                return (q.Options ?? []).Contains(raw) ? null : "invalid_choice";
            case "date":
                if (!DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return "invalid_date";
                value = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                return null;
            case "number":
                if (raw.Length > 30 || !decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return "invalid_number";
                value = n.ToString(CultureInfo.InvariantCulture);
                return null;
            case "yesno":
                var yn = raw.ToLowerInvariant();
                if (yn is not ("yes" or "no")) return "invalid_yesno";
                value = yn;
                return null;
            case "person":
                if (!Guid.TryParse(raw, out var id) || !people.Contains(id)) return "invalid_person";
                value = id.ToString();
                return null;
            default:
                return null;
        }
    }

    /// An answer as text for the task description ("Estimated cost: 4500000", "Needs a PC: Yes", "Contact: Rina").
    public static string Display(FormQuestionDto q, string value, IReadOnlyDictionary<Guid, string> names) => q.Type switch
    {
        "yesno" => value == "yes" ? "Yes" : "No",
        "person" => Guid.TryParse(value, out var id) && names.TryGetValue(id, out var name) ? name : "",
        _ => value,
    };
}
