using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace IPop.Application.Files;

/// <summary>
/// Why a NAS call got no usable answer (audit C-4): one stable code per cause, so ICT can tell a timeout from
/// a refused connection, a TLS/pin failure, an HTTP status or a DNS failure without reading the API log.
/// Codes: timeout | refused | no_route | dns | tls | network | bad_reply | http_NNN | other.
/// Never an exception name or message (those can carry addresses).
/// </summary>
public static class NasCause
{
    public const string Timeout = "timeout", Refused = "refused", NoRoute = "no_route", Dns = "dns", Tls = "tls",
        Network = "network", BadReply = "bad_reply", Other = "other";

    public static string Http(int status) => $"http_{status}";

    public static bool IsHttp(string? cause) => HttpStatus(cause) is not null;

    public static int? HttpStatus(string? cause) =>
        cause is { } c && c.StartsWith("http_", StringComparison.Ordinal) && int.TryParse(c.AsSpan(5), out var s) ? s : null;

    /// <summary>Classifies a transport exception (outermost first, so the most specific wrapper wins).</summary>
    public static string From(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case AuthenticationException: return Tls;
                case HttpRequestException { StatusCode: { } code }: return Http((int)code);
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }: return Tls;
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }: return Dns;
                case SocketException se:
                    switch (se.SocketErrorCode)
                    {
                        case SocketError.ConnectionRefused: return Refused;
                        case SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData: return Dns;
                        case SocketError.TimedOut: return Timeout;
                        case SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown: return NoRoute;
                        case SocketError.ConnectionReset or SocketError.ConnectionAborted: return Network;
                    }
                    break;
                case TaskCanceledException or TimeoutException: return Timeout;
                case JsonException: return BadReply;
            }
        }
        return ex is IOException ? Network : Other;
    }

    /// <summary>
    /// True when no connection could be opened (connect timeout, refused, no route, DNS, TLS), as opposed to a NAS that
    /// accepted the request and answers slowly or drops it. SocketsHttpHandler reports its ConnectTimeout as a
    /// cancellation around a <see cref="TimeoutException"/>; a request cancelled by our own time limit has none.
    /// </summary>
    public static bool IsNoConnection(Exception ex) => ex switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
            or HttpRequestError.NameResolutionError } => true,
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };

    /// <summary>Short English wording of a cause for status lines and the ICT ticket; null when unknown.</summary>
    public static string? Describe(string? cause) => cause switch
    {
        null or "" or Other => null,
        Timeout => "timed out",
        Refused => "connection refused",
        NoRoute => "no route to the NAS",
        Dns => "name lookup (DNS) failed",
        Tls => "TLS or certificate check failed",
        Network => "connection dropped",
        BadReply => "unreadable answer",
        _ when HttpStatus(cause) is { } s => $"HTTP {s}",
        _ => null,
    };
}
