using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace IPop.Infrastructure.Calendar.External;

/// One calendar collection under the user's CalDAV calendar home. Href is server-relative.
public sealed record CalDavCollection(string Href, string Name, bool Events);

/// The server refused the credential (HTTP 401 from CalDAV, invalid_grant from Google). Sync must stop at once:
/// retrying an App Password MDaemon rejected only risks locking the mailbox.
public sealed class ExternalAuthException(string message) : Exception(message);

public interface ICalDavClient
{
    /// Base URL from server configuration (CalDav:BaseUrl); null when missing or not https.
    Uri? BaseUrl { get; }
    /// /.well-known/caldav → current-user-principal → calendar-home-set → Depth 1 list of calendars.
    Task<IReadOnlyList<CalDavCollection>> DiscoverAsync(string email, string password, CancellationToken ct);
    /// REPORT calendar-query with &lt;expand&gt; for the window; returns each resource's calendar-data (iCalendar text).
    Task<IReadOnlyList<string>> QueryAsync(string email, string password, string collectionHref, DateTime fromUtc, DateTime toUtc, CancellationToken ct);
}

/// CalDAV over HttpClient + XDocument (RFC 4791 / 6764), no extra package. SSRF-safe: every request goes to the one
/// configured host; hrefs and redirects that point anywhere else are refused, so the App Password never leaves it.
public sealed class HttpCalDavClient(HttpClient http, ExternalCalendarOptions options) : ICalDavClient
{
    private static readonly XNamespace D = "DAV:";
    private static readonly XNamespace C = "urn:ietf:params:xml:ns:caldav";
    private const int MaxRedirects = 3;

    public Uri? BaseUrl => options.CalDavBase;

    public async Task<IReadOnlyList<CalDavCollection>> DiscoverAsync(string email, string password, CancellationToken ct)
    {
        var baseUrl = BaseUrl ?? throw new InvalidOperationException("CalDAV is not configured.");
        const string principalBody = """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:"><d:prop><d:current-user-principal/></d:prop></d:propfind>""";
        var (wellKnownDoc, wellKnownUrl) = await SendAsync("PROPFIND", new Uri(baseUrl, "/.well-known/caldav"), principalBody, 0, email, password, ct);
        var principalHref = wellKnownDoc.Descendants(D + "current-user-principal").Descendants(D + "href").Select(h => h.Value.Trim()).FirstOrDefault();
        var principalUrl = principalHref is null ? wellKnownUrl : Resolve(principalHref);

        const string homeBody = """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><c:calendar-home-set/></d:prop></d:propfind>""";
        var (homeDoc, _) = await SendAsync("PROPFIND", principalUrl, homeBody, 0, email, password, ct);
        var homeHref = homeDoc.Descendants(C + "calendar-home-set").Descendants(D + "href").Select(h => h.Value.Trim()).FirstOrDefault()
            ?? throw new HttpRequestException("CalDAV: no calendar-home-set");

        const string listBody = """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><d:resourcetype/><d:displayname/><c:supported-calendar-component-set/></d:prop></d:propfind>""";
        var (listDoc, _) = await SendAsync("PROPFIND", Resolve(homeHref), listBody, 1, email, password, ct);
        return ParseCollections(listDoc);
    }

    public async Task<IReadOnlyList<string>> QueryAsync(string email, string password, string collectionHref, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var start = fromUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var end = toUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var body = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:prop><d:getetag/><c:calendar-data><c:expand start="{start}" end="{end}"/></c:calendar-data></d:prop>
              <c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="VEVENT"><c:time-range start="{start}" end="{end}"/></c:comp-filter></c:comp-filter></c:filter>
            </c:calendar-query>
            """;
        var (doc, _) = await SendAsync("REPORT", Resolve(collectionHref), body, 1, email, password, ct);
        return doc.Descendants(C + "calendar-data").Select(x => x.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
    }

    /// The calendars of a Depth 1 PROPFIND on the calendar home (the home itself and non-calendars are skipped).
    public static List<CalDavCollection> ParseCollections(XDocument doc)
    {
        var list = new List<CalDavCollection>();
        foreach (var r in doc.Root?.Elements(D + "response") ?? [])
        {
            var href = r.Element(D + "href")?.Value.Trim();
            var prop = r.Elements(D + "propstat").Where(ps => (ps.Element(D + "status")?.Value ?? "").Contains(" 200"))
                .Select(ps => ps.Element(D + "prop")).FirstOrDefault(p => p is not null);
            if (href is null || prop is null) continue;
            if (prop.Element(D + "resourcetype")?.Element(C + "calendar") is null) continue;
            var comps = prop.Element(C + "supported-calendar-component-set")?.Elements(C + "comp")
                .Select(c => (string?)c.Attribute("name") ?? "").ToList() ?? [];
            // No component set advertised = VEVENT allowed (RFC 4791 §5.2.3).
            var events = comps.Count == 0 || comps.Contains("VEVENT", StringComparer.OrdinalIgnoreCase);
            var name = prop.Element(D + "displayname")?.Value.Trim();
            if (string.IsNullOrEmpty(name)) name = Uri.UnescapeDataString(href.TrimEnd('/').Split('/').LastOrDefault() ?? "Calendar");
            list.Add(new CalDavCollection(href, name.Length > 200 ? name[..200] : name, events));
        }
        return list;
    }

    /// A server href (absolute path or URL) on the configured host only.
    public Uri Resolve(string href)
    {
        var baseUrl = BaseUrl ?? throw new InvalidOperationException("CalDAV is not configured.");
        if (!Uri.TryCreate(baseUrl, href, out var url) || !SameOrigin(url, baseUrl))
            throw new HttpRequestException("CalDAV: the server pointed to another host; refused.");
        return url;
    }

    public static bool SameOrigin(Uri a, Uri b) =>
        a.IsAbsoluteUri && b.IsAbsoluteUri && a.Scheme == Uri.UriSchemeHttps && a.Scheme == b.Scheme
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    private async Task<(XDocument Doc, Uri Url)> SendAsync(string method, Uri url, string body, int depth, string email, string password, CancellationToken ct)
    {
        var baseUrl = BaseUrl ?? throw new InvalidOperationException("CalDAV is not configured.");
        for (var hop = 0; ; hop++)
        {
            if (!SameOrigin(url, baseUrl)) throw new HttpRequestException("CalDAV: refused a request to another host.");
            using var req = new HttpRequestMessage(new HttpMethod(method), url) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };
            req.Headers.Add("Depth", depth.ToString(CultureInfo.InvariantCulture));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{password}")));
            // The whole answer is read here: HttpClient.Timeout and MaxResponseContentBufferSize stop at the headers with
            // ResponseHeadersRead, and a server that stalls mid-body would hold the account lock and every account after it.
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized) throw new ExternalAuthException("App Password rejected (401)");
            if ((int)res.StatusCode is 301 or 302 or 307 or 308 && res.Headers.Location is { } loc && hop < MaxRedirects)
            {
                url = new Uri(url, loc);
                continue;
            }
            if (res.StatusCode != (HttpStatusCode)207 && !res.IsSuccessStatusCode)
                throw new HttpRequestException($"CalDAV {method} answered {(int)res.StatusCode}", null, res.StatusCode);
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            return (await LoadXmlAsync(stream, ct), url);
        }
    }

    /// XML without DTDs or external entities (no XXE), capped by the HttpClient's response size.
    public static async Task<XDocument> LoadXmlAsync(Stream stream, CancellationToken ct)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, Async = true, MaxCharactersInDocument = 32_000_000 };
        using var reader = XmlReader.Create(stream, settings);
        return await XDocument.LoadAsync(reader, LoadOptions.None, ct);
    }
}
