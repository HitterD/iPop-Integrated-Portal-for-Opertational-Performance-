using System.Net;

namespace IPop.Notifier.Core;

/// A chat reply that quotes the message it answers (a Windows toast's "Send"; the pages' twin is chatReply in
/// Ui/bridge.js). When that message was deleted meanwhile the server answers 404: the same words go without the quote
/// rather than being lost.
public static class QuotedReply
{
    public static async Task<HttpResponseMessage> SendAsync(string text, Guid? quote, Func<object, Task<HttpResponseMessage>> post)
    {
        var key = Guid.NewGuid();
        var res = await post(new { content = text, idempotencyKey = key, replyToId = quote });
        if (quote is null || res.StatusCode != HttpStatusCode.NotFound) return res;
        res.Dispose();
        return await post(new { content = text, idempotencyKey = key, replyToId = (Guid?)null });
    }
}
