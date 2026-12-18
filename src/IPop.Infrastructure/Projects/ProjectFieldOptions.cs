using System.Text.Json;
using System.Text.RegularExpressions;
using IPop.Core.Entities;

namespace IPop.Infrastructure.Projects;

/// <summary>
/// Option lists of the choice field types. Dropdown keeps its plain JSON string array; Label stores
/// <c>[{"name":..,"color":"#rrggbb"}]</c> in the same <see cref="ProjectField.OptionsJson"/> column, so no migration.
/// </summary>
public static partial class ProjectFieldOptions
{
    public const int MaxOptions = 50, MaxNameLength = 100;

    /// The status palette, used when a Label option arrives without a colour.
    public static readonly string[] Palette =
        ["#579bfc", "#a25ddc", "#5b636b", "#00c875", "#fdab3d", "#e2445c", "#0e9aa7", "#e05a9b", "#b97f05", "#b9bcc0"];

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();

    public sealed record Option(string Name, string Color);

    public static bool IsChoice(string type) => type is "Dropdown" or "Label";

    /// Normalised options, or null when a name is empty/too long/duplicated, a colour is not #rrggbb, or the count is off.
    public static List<Option>? Validate(string type, IReadOnlyList<string>? names, IReadOnlyList<string>? colors)
    {
        if (!IsChoice(type)) return names is null or { Count: 0 } ? [] : null;
        if (names is null || names.Count is < 1 or > MaxOptions) return null;
        var trimmed = names.Select(o => o?.Trim() ?? "").ToList();
        if (trimmed.Any(o => o.Length is 0 or > MaxNameLength)
            || trimmed.Distinct(StringComparer.OrdinalIgnoreCase).Count() != trimmed.Count) return null;
        var result = new List<Option>();
        for (var i = 0; i < trimmed.Count; i++)
        {
            var color = colors is not null && i < colors.Count ? colors[i]?.Trim() : null;
            if (!string.IsNullOrEmpty(color) && !HexColor().IsMatch(color)) return null;
            result.Add(new Option(trimmed[i], string.IsNullOrEmpty(color) ? Palette[i % Palette.Length] : color.ToLowerInvariant()));
        }
        return result;
    }

    public static string? Serialize(string type, IReadOnlyList<Option> options) => type switch
    {
        "Dropdown" => JsonSerializer.Serialize(options.Select(o => o.Name)),
        "Label" => JsonSerializer.Serialize(options.Select(o => new { name = o.Name, color = o.Color })),
        _ => null
    };

    /// Reads either stored shape, so a field saved before Label existed still parses.
    public static List<Option> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            var result = new List<Option>();
            foreach (var item in JsonSerializer.Deserialize<List<JsonElement>>(json) ?? [])
            {
                if (item.ValueKind == JsonValueKind.String) result.Add(new Option(item.GetString() ?? "", ""));
                else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name))
                    result.Add(new Option(name.GetString() ?? "",
                        item.TryGetProperty("color", out var c) ? c.GetString() ?? "" : ""));
            }
            return result;
        }
        catch (JsonException) { return []; }
    }
}
