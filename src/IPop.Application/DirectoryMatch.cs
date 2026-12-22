namespace IPop.Application;

/// Directory people search, shared by the API (desktop list) and the phone list so both find the same people:
/// name, extension, department, section, site and e-mail; NIK and position only when the caller puts them in
/// (Admin). One or two wrong letters are forgiven, but only when nothing matches as typed.
public static class DirectoryMatch
{
    /// One person's searchable text, lower-cased once so typing does not redo it for thousands of rows.
    public sealed class Facts
    {
        internal string Name { get; init; } = default!;
        internal string[] NameWords { get; init; } = default!;
        internal string Extension { get; init; } = default!;
        internal string Unit { get; init; } = default!;
        internal string Site { get; init; } = default!;
        internal string Email { get; init; } = default!;
        internal string Private { get; init; } = default!;

        public static Facts Of(string? name, string? extension, string? department, string? section, string? site,
            string? email, string? nik = null, string? position = null)
        {
            var plain = Plain(name);
            return new Facts
            {
                Name = plain,
                NameWords = plain.Split([' ', '.', '-'], StringSplitOptions.RemoveEmptyEntries),
                Extension = Plain(extension),
                Unit = Plain($"{department} {section}"),
                Site = Plain(site),
                Email = (email ?? "").ToLowerInvariant(),
                Private = Plain($"{nik} {position}"),
            };
        }
    }

    /// The words of a query as they are compared: lower case, without apostrophes ("Mu'in" is found by "muin").
    public static string[] Words(string? query) =>
        Plain(IPop.Application.Search.PeopleSearch.NormalizeQuery(query)).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string Plain(string? text) => string.IsNullOrEmpty(text) ? ""
        : text.Replace("'", "").Replace("’", "").Replace("`", "").Replace("\"", "").Trim().ToLowerInvariant();

    /// The people who match every word of the query, each with a rank (higher first). Fuzzy = nobody matched as typed,
    /// so these are the closest names. An empty query matches nobody: callers list everyone themselves.
    public static (List<(T Item, double Score)> Hits, bool Fuzzy) Find<T>(IEnumerable<T> people, Func<T, Facts> facts, string? query)
    {
        var words = Words(query);
        if (words.Length == 0) return ([], false);
        var list = people as IReadOnlyCollection<T> ?? people.ToList();
        var hits = Run(list, facts, words, fuzzy: false);
        if (hits.Count > 0) return (hits, false);
        hits = Run(list, facts, words, fuzzy: true);
        return (hits, hits.Count > 0);
    }

    /// The characters of <paramref name="text"/> to highlight for a query, as (start, length), in order: each word where it
    /// was typed (apostrophes ignored), or with <paramref name="fuzzy"/> the whole name part a typo was taken for.
    public static List<(int Start, int Length)> Spans(string? text, string? query, bool fuzzy = false)
    {
        var words = Words(query);
        if (string.IsNullOrEmpty(text) || words.Length == 0) return [];
        var plain = new System.Text.StringBuilder(text.Length);
        var at = new List<int>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '\'' or '’' or '`' or '"') continue;
            plain.Append(char.ToLowerInvariant(text[i]));
            at.Add(i);
        }
        var hay = plain.ToString();
        var marked = new bool[text.Length];
        void Mark(int from, int length)
        {
            for (var i = at[from]; i <= at[from + length - 1]; i++) marked[i] = true;
        }
        foreach (var word in words)
        {
            var found = hay.IndexOf(word, StringComparison.Ordinal);
            if (found >= 0) { Mark(found, word.Length); continue; }
            if (!fuzzy || word.Length <= 3) continue;
            var allowed = word.Length > 7 ? 2 : 1;
            for (var start = 0; start < hay.Length;)
            {
                var end = hay.IndexOfAny([' ', '.', '-'], start);
                if (end < 0) end = hay.Length;
                if (end - start > 2 && PrefixDistance(word, hay[start..end]) <= allowed) { Mark(start, end - start); break; }
                start = end + 1;
            }
        }
        var spans = new List<(int, int)>();
        for (var i = 0; i < text.Length; i++)
        {
            if (!marked[i]) continue;
            var from = i;
            while (i + 1 < text.Length && marked[i + 1]) i++;
            spans.Add((from, i - from + 1));
        }
        return spans;
    }

    private static List<(T, double)> Run<T>(IEnumerable<T> people, Func<T, Facts> facts, string[] words, bool fuzzy)
    {
        var hits = new List<(T, double)>();
        foreach (var person in people)
        {
            var f = facts(person);
            double total = 0;
            foreach (var word in words)
            {
                var score = Score(f, word, fuzzy);
                if (score == 0) { total = 0; break; }
                total += score;
            }
            if (total > 0) hits.Add((person, total));
        }
        return hits;
    }

    private static double Score(Facts f, string word, bool fuzzy)
    {
        if (f.Name.StartsWith(word, StringComparison.Ordinal)) return 10;
        if (f.Extension.StartsWith(word, StringComparison.Ordinal)) return 9;
        foreach (var part in f.NameWords) if (part.StartsWith(word, StringComparison.Ordinal)) return 8;
        if (f.Name.Contains(word, StringComparison.Ordinal)) return 6;
        if (f.Private.Contains(word, StringComparison.Ordinal)) return 5;
        if (f.Unit.Contains(word, StringComparison.Ordinal)) return 4;
        if (f.Site.Contains(word, StringComparison.Ordinal)) return 3;
        if (EmailContains(f.Email, word)) return 2;
        if (!fuzzy || word.Length <= 3) return 0;
        var allowed = word.Length > 7 ? 2 : 1;
        foreach (var part in f.NameWords)
            if (part.Length > 2 && PrefixDistance(word, part) <= allowed) return 1;
        return 0;
    }

    /// Only the part before "@", so the company domain does not match everyone; a query with "@" matches the address.
    private static bool EmailContains(string email, string word)
    {
        var at = word.Contains('@') ? -1 : email.IndexOf('@');
        return (at < 0 ? email.AsSpan() : email.AsSpan(0, at)).Contains(word, StringComparison.Ordinal);
    }

    /// Edit distance from the typed word to the closest beginning of a name part, so a typo is forgiven while typing.
    private static int PrefixDistance(string typed, string part)
    {
        var length = Math.Min(part.Length, typed.Length + 2);
        if (length < typed.Length - 2) return 3;
        Span<int> row = stackalloc int[length + 1];
        for (var j = 0; j <= length; j++) row[j] = j;
        for (var i = 1; i <= typed.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above + 1, row[j - 1] + 1), diagonal + (typed[i - 1] == part[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        var best = int.MaxValue;
        for (var j = Math.Max(0, typed.Length - 1); j <= length; j++) best = Math.Min(best, row[j]);
        return best;
    }
}
