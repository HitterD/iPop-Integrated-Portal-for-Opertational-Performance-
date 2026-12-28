using System.Text;

namespace IPop.Application.Notifications;

/// Whose job title turns Important only on by default (owner, 2026-12-23): directors, GM, Head of and managers; assistant
/// managers are not included. Titles are typed by hand in HRIS, so only whole words count and the exceptions go first.
/// Server only: neither the title nor the outcome goes to anyone but admins. docs: contract section 6; the read-only query
/// with the same rules is in the report of PR N3, so change both.
public static class ImportantOnlyRoster
{
    public const string Director = "director", GeneralManager = "gm", Head = "head", Manager = "manager";

    private static readonly string[] Never = ["ASST", "ASSISTANT", "HELPER", "TESTING"];
    private static readonly (string Group, string[] Words)[] Groups =
    [
        (Director, ["DIRECTOR", "DIREKTUR", "BOD"]),
        (GeneralManager, ["GM", "GENERAL MANAGER"]),
        (Head, ["HEAD OF"]),
        (Manager, ["MANAGER", "MGR"]),
    ];

    /// The group this person belongs to, or null. The HRIS title decides; the one typed in iPop only when HRIS has none.
    public static string? GroupOf(string? hrisPosition, string? position)
    {
        var title = Words(string.IsNullOrWhiteSpace(hrisPosition) ? position : hrisPosition);
        if (Never.Any(w => Has(title, w))) return null;
        return Groups.FirstOrDefault(g => g.Words.Any(w => Has(title, w))).Group;
    }

    /// " HEAD OF ICT ": upper case, anything but letters and digits is one space, a space at both ends.
    private static string Words(string? title)
    {
        var sb = new StringBuilder(" ");
        foreach (var c in (title ?? "").ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (sb[^1] != ' ') sb.Append(' ');
        }
        if (sb[^1] != ' ') sb.Append(' ');
        return sb.ToString();
    }

    private static bool Has(string title, string words) => title.Contains($" {words} ", StringComparison.Ordinal);
}
