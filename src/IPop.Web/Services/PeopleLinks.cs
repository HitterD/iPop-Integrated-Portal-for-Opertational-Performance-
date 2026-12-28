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
    [Obsolete(NikCompat.Plan)]
    public string Token(string? key) => KeyToken(key);

    private string KeyToken(string? key)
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

    public string Token(Guid userId) => KeyToken(userId.ToString("D"));

    /// A missing or empty id gives "" (no token), never an exception.
    public string Token(Guid? userId) => userId is { } id && id != Guid.Empty ? Token(id) : "";

    [Obsolete(NikCompat.Plan)]
    public string Tokens(IEnumerable<string?> niks) =>
        string.Join(",", niks.Select(KeyToken).Where(t => t.Length > 0));

    public string Tokens(IEnumerable<Guid> userIds) =>
        string.Join(",", userIds.Select(id => Token((Guid?)id)).Where(t => t.Length > 0));

    /// The key behind a token (a NIK, or a user id for tokens made from one), or the value itself when it
    /// isn't one of ours (legacy NIK links).
    [Obsolete(NikCompat.Plan)]
    public string? Nik(string? tokenOrNik) => KeyOf(tokenOrNik);

    private string? KeyOf(string? tokenOrNik)
    {
        if (string.IsNullOrWhiteSpace(tokenOrNik)) return null;
        var v = tokenOrNik.Trim();
        return _keyByToken.TryGetValue(v, out var key) ? key : v;
    }

    [Obsolete(NikCompat.Plan)]
    public List<string> Niks(string? csv) =>
        Split(csv).Select(KeyOf).OfType<string>().ToList();

    /// The user id behind a token, or a raw Guid; null for a NIK (old tab or bookmark): the caller then falls
    /// back to <see cref="Nik"/>, which every person endpoint of step A still accepts.
    public Guid? UserId(string? tokenOrId) => Guid.TryParse(KeyOf(tokenOrId), out var id) ? id : null;

    public List<Guid> UserIds(string? csv) => Split(csv).Select(UserId).OfType<Guid>().ToList();

    [Obsolete(NikCompat.Plan)]
    public string Chat(string nik) => $"/chat?p={KeyToken(nik)}";
    [Obsolete(NikCompat.Plan)]
    public string Mail(string nik) => $"/mail?to={KeyToken(nik)}&compose=1";
    [Obsolete(NikCompat.Plan)]
    public string Profile(string nik) => $"/directory/person/{KeyToken(nik)}";
    [Obsolete(NikCompat.Plan)]
    public string Calendar(string nik) => $"/calendar/person/{KeyToken(nik)}";
    /// Calendar → New meeting with this person.
    [Obsolete(NikCompat.Plan)]
    public string Invite(string nik) => $"/calendar?invite={KeyToken(nik)}";

    public string Chat(Guid userId) => $"/chat?p={Token(userId)}";
    public string Mail(Guid userId) => $"/mail?to={Token(userId)}&compose=1";
    public string Profile(Guid userId) => $"/directory/person/{Token(userId)}";
    public string Calendar(Guid userId) => $"/calendar/person/{Token(userId)}";
    public string Invite(Guid userId) => $"/calendar?invite={Token(userId)}";

    private static string[] Split(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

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
