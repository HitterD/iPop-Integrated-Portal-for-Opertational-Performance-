using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPop.Application.Tickets;

namespace IPop.Tests;

/// Which ticket references iDesk's "ipop" API accepts, so a fake iDesk refuses what the real one refuses
/// (iDesk PR #246, head 98e5229a):
///   GET  tickets/{x}                    ticket number (case-sensitive) or hyphenated ticket id (any case)
///   GET  tickets/{x}/messages           ticket number only (getMessages)
///   POST tickets/{x}/messages           ticket number or ticket id (reply)
///   POST tickets/{x}/confirm-resolution ticket id only (ParseUUIDPipe, 400 otherwise)
/// PR #246 is not merged or deployed: iDesk main reads GET tickets/{x} by number only (readsById/ReadsById false).
internal static partial class IdeskContract
{
    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex Uuid();

    public static bool IsId(string reference) => Uuid().IsMatch(reference);

    /// A stable ticket id for a fake that only knows numbers.
    public static string IdFor(string number) => new Guid(MD5.HashData(Encoding.UTF8.GetBytes(number))).ToString("D");

    /// GET tickets/{x} against tickets a test keyed by ticket number: by number, or by ticket id.
    public static IdeskResult<IdeskTicket> Read(IReadOnlyDictionary<string, IdeskResult<IdeskTicket>> byNumber,
        string reference, bool readsById = true)
    {
        if (!IsId(reference))
            return byNumber.TryGetValue(reference, out var found) ? found : new(IdeskOutcome.NotFound);
        var byId = readsById
            ? byNumber.Values.FirstOrDefault(r => string.Equals(r.Value?.TicketId, reference, StringComparison.OrdinalIgnoreCase))
            : null;
        return byId ?? new(IdeskOutcome.NotFound);
    }

    /// iDesk's HttpExceptionFilter body for a ticket it does not show this app.
    public static object NotFoundBody(string reference, bool chat = false) => new
    {
        statusCode = 404,
        timestamp = DateTime.UtcNow.ToString("O"),
        path = $"/v1/integrations/ipop/tickets/{Uri.EscapeDataString(reference)}{(chat ? "/messages" : "")}",
        message = $"No ticket {reference} visible to this app",
    };

    /// The two ticket reads over HTTP, for tests that go through the real HttpIdeskClient.
    public sealed class Reads : HttpMessageHandler
    {
        public sealed record Ticket(string Id, string Number, string RequesterNik, string AssigneeNik);

        public List<Ticket> Tickets { get; } = [];
        public bool ReadsById { get; set; } = true;
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var parts = path[(path.LastIndexOf("/tickets/", StringComparison.Ordinal) + "/tickets/".Length)..].Split('/');
            var (reference, chat) = (Uri.UnescapeDataString(parts[0]), parts.Length > 1);
            Asked.Add(chat ? reference + "/messages" : reference);
            var t = Tickets.FirstOrDefault(x => IsId(reference)
                ? !chat && ReadsById && string.Equals(x.Id, reference, StringComparison.OrdinalIgnoreCase)
                : x.Number == reference);
            if (t is null) return Answer(HttpStatusCode.NotFound, NotFoundBody(reference, chat));
            return Answer(HttpStatusCode.OK, chat
                ? new { ticketNumber = t.Number, messages = Array.Empty<object>() }
                : new
                {
                    ticketId = t.Id, ticketNumber = t.Number, origin = "IDESK", status = "IN_PROGRESS", priority = "HIGH",
                    title = "Wifi lantai 2 mati", requester = new { nik = t.RequesterNik, name = "Rina" },
                    assignee = new { nik = t.AssigneeNik, name = "Rizky" },
                });
        }

        private static Task<HttpResponseMessage> Answer(HttpStatusCode status, object body) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
    }
}
