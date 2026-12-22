namespace IPop.Application;

/// HRIS names arrive in capitals ("GO SONNY GOZALI", "M. KHUBAN MUSAFA"). These helpers only
/// shape what is shown; the stored name is never changed.
public static class PersonName
{
    /// Title Case for display: "GO SONNY GOZALI" → "Go Sonny Gozali", "M. AL QODIM" → "M. Al Qodim".
    /// Names already typed in mixed case are left alone (someone chose "McDonald" on purpose).
    public static string Display(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var words = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (name.Any(char.IsLower)) return string.Join(' ', words);
        return string.Join(' ', words.Select(TitleWord));
    }

    /// The name for tight spots (chips, previews, "X mentioned you"): the first two words,
    /// after a leading abbreviated prefix like "M." / "MOH." / "R." — so "GO SONNY GOZALI"
    /// becomes "Go Sonny" rather than "Go", and "M. KHUBAN MUSAFA" becomes "Khuban Musafa".
    public static string Short(string? name)
    {
        var words = Display(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && words[0].EndsWith('.')) words.RemoveAt(0);
        return string.Join(' ', words.Take(2));
    }

    /// One word to call someone by: the first word that is a name, not an initial or a stray mark. "A MUIN SYAHPUTRA" →
    /// "Muin", "M.R. HIDAYAT" → "Hidayat", "'IZZUDDIN" keeps its apostrophe. A name of only initials stays whole.
    public static string First(string? name)
    {
        var words = Display(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.FirstOrDefault(w => !w.EndsWith('.') && w.Split('.').Any(part => part.Count(char.IsLetter) > 1))
            ?? string.Join(' ', words);
    }

    /// Where a name sorts and which letter it is filed under: a leading apostrophe ("'IZZUDDIN") is not a letter.
    public static string SortKey(string? name) => (name ?? "").TrimStart('\'', '’', '`', '"', ' ');

    private static string TitleWord(string w)
    {
        // Vowel-less initials ("KD", "RM") stay as written.
        if (w.Length <= 3 && !w.Any(c => "AEIOUY".Contains(c))) return w;
        var chars = w.ToLowerInvariant().ToCharArray();
        // Capitalise after the start and after - . so "SITI-AISYAH" reads right. After an apostrophe only when at most one
        // letter comes before it: "O'Neil" and "'Izzuddin", but "Mu'in" and "Ja'far".
        for (var i = 0; i < chars.Length; i++)
            if (i == 0 || chars[i - 1] is '-' or '.' || chars[i - 1] == '\'' && (i <= 2 || chars[i - 3] is '-' or '.'))
                chars[i] = char.ToUpperInvariant(chars[i]);
        return new string(chars);
    }
}
