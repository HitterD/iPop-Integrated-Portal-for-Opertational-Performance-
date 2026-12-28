namespace IPop.Application;

/// Which accounts are a person. Shared devices, tests and bare numbers came in with the HR data; the Directory leaves
/// them out of its lists and counts, and an Admin finds them under "Data to fix". Display only: no row is changed.
/// This is the one place to add a rule.
public static class DirectoryAccounts
{
    /// Why the account is not a person ("Number only"), or null for a person.
    /// Only a name with no letter at all counts (owner rule A, 2026-12-22): it can never hide a real person.
    public static string? NotAPersonReason(string? name)
        => string.IsNullOrEmpty(name) || !name.Any(char.IsLetter) ? "Number only" : null;

    public static bool IsPerson(string? name) => NotAPersonReason(name) is null;
}
