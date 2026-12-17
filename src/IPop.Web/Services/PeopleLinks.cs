namespace IPop.Web.Services;

/// Office policy keeps NIKs out of the address bar, so in-app deep links (/chat?p=…, /mail?to=…,
/// /calls?callee=…, /directory/person/…) carry a per-tab token instead. Tokens live only in this
/// tab's memory: after a reload an old token resolves to nothing and the page simply opens plain.
/// A raw NIK still resolves too, so links bookmarked before the change keep working.
///
/// Item 230 step B: a token can stand for a user id (Guid) instead of a NIK. <see cref="UserId"/> reads the id
/// back (a raw Guid in an old or hand-made link works too). Compat until step C: <see cref="Nik"/> returns
/// whatever key the token holds, so a page that still reads NIKs only gets an id from a producer that already
/// passes ids; move the receiving page to <see cref="UserId"/> before (or with) its producers.
public sealed class PeopleLinks
{
    private readonly Dictionary<string, string> _keyByToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _tokenByKey = new(StringComparer.OrdinalIgnoreCase);

    /// Token for a NIK (legacy) or a user id in "D" format. A missing key (null/blank, e.g. a person row
    /// without a NIK for a non-admin viewer) gives "": the link then opens the page plain instead of throwing.
    public string Token(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        key = key.Trim();
        if (_tokenByKey.TryGetValue(key, out var t)) return t;
        do t = "p" + Random.Shared.NextInt64(0x10000000000, 0xFFFFFFFFFFFF).ToString("x");
        while (_keyByToken.ContainsKey(t));
        _tokenByKey[key] = t;
        _keyByToken[t] = key;
        return t;
    }

    public string Token(Guid userId) => Token(userId.ToString("D"));

    /// A missing or empty id gives "" (no token), never an exception.
    public string Token(Guid? userId) => userId is { } id && id != Guid.Empty ? Token(id) : "";

    public string Tokens(IEnumerable<string?> niks) =>
        string.Join(",", niks.Select(k => Token(k)).Where(t => t.Length > 0));

    public string Tokens(IEnumerable<Guid> userIds) =>
        string.Join(",", userIds.Select(id => Token((Guid?)id)).Where(t => t.Length > 0));

    /// The key behind a token (a NIK, or a user id for tokens made from one), or the value itself when it
    /// isn't one of ours (legacy NIK links).
    public string? Nik(string? tokenOrNik)
    {
        if (string.IsNullOrWhiteSpace(tokenOrNik)) return null;
        var v = tokenOrNik.Trim();
        return _keyByToken.TryGetValue(v, out var key) ? key : v;
    }

    public List<string> Niks(string? csv) =>
        Split(csv).Select(Nik).OfType<string>().ToList();

    /// The user id behind a token, or a raw Guid; null for a NIK (old tab or bookmark): the caller then falls
    /// back to <see cref="Nik"/>, which every person endpoint of step A still accepts.
    public Guid? UserId(string? tokenOrId) => Guid.TryParse(Nik(tokenOrId), out var id) ? id : null;

    public List<Guid> UserIds(string? csv) => Split(csv).Select(UserId).OfType<Guid>().ToList();

    public string Chat(string nik) => $"/chat?p={Token(nik)}";
    public string Mail(string nik) => $"/mail?to={Token(nik)}&compose=1";
    public string Profile(string nik) => $"/directory/person/{Token(nik)}";
    public string Calendar(string nik) => $"/calendar/person/{Token(nik)}";
    /// Calendar → New meeting with this person.
    public string Invite(string nik) => $"/calendar?invite={Token(nik)}";

    public string Chat(Guid userId) => Chat(userId.ToString("D"));
    public string Mail(Guid userId) => Mail(userId.ToString("D"));
    public string Profile(Guid userId) => Profile(userId.ToString("D"));
    public string Calendar(Guid userId) => Calendar(userId.ToString("D"));
    public string Invite(Guid userId) => Invite(userId.ToString("D"));

    private static string[] Split(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    public void RememberName(string nik, string name) => _names[nik] = name;

    /// Display name for a NIK (e.g. a news "user" target), looked up once per tab.
    public async Task<string> NameAsync(AuthState auth, string nik)
    {
        if (_names.TryGetValue(nik, out var n)) return n;
        try
        {
            var d = await auth.GetAsync<DirectoryEmployeeDto>($"/api/chat/users/{Uri.EscapeDataString(nik)}");
            if (d is not null) return _names[nik] = d.Name;
        }
        catch { }
        return "Unknown person";
    }
}
