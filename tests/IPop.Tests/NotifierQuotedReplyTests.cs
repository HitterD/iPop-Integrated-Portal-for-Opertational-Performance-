using System.Net;
using System.Text.Json;
using IPop.Notifier.Core;
using Xunit;

namespace IPop.Tests;

/// The reply typed in a chat toast quotes the message the toast showed, and is not lost when that message is gone.
public class NotifierQuotedReplyTests
{
    private static async Task<(List<JsonElement> Sent, HttpStatusCode Result)> Send(Guid? quote, params HttpStatusCode[] answers)
    {
        var sent = new List<JsonElement>();
        using var res = await QuotedReply.SendAsync("on my way", quote, body =>
        {
            sent.Add(JsonSerializer.SerializeToElement(body));
            return Task.FromResult(new HttpResponseMessage(answers[sent.Count - 1]));
        });
        return (sent, res.StatusCode);
    }

    [Fact]
    public async Task Quotes_the_message_the_toast_showed()
    {
        var quote = Guid.NewGuid();
        var (sent, result) = await Send(quote, HttpStatusCode.OK);
        var body = Assert.Single(sent);
        Assert.Equal("on my way", body.GetProperty("content").GetString());
        Assert.Equal(quote, body.GetProperty("replyToId").GetGuid());
        Assert.Equal(HttpStatusCode.OK, result);
    }

    [Fact]
    public async Task A_deleted_message_does_not_lose_the_reply()
    {
        var (sent, result) = await Send(Guid.NewGuid(), HttpStatusCode.NotFound, HttpStatusCode.OK);
        Assert.Equal(2, sent.Count);
        Assert.Equal(JsonValueKind.Null, sent[1].GetProperty("replyToId").ValueKind);
        Assert.Equal(sent[0].GetProperty("content").GetString(), sent[1].GetProperty("content").GetString());
        Assert.Equal(sent[0].GetProperty("idempotencyKey").GetGuid(), sent[1].GetProperty("idempotencyKey").GetGuid());
        Assert.Equal(HttpStatusCode.OK, result);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Another_failure_is_not_sent_twice(HttpStatusCode status)
    {
        var (sent, result) = await Send(Guid.NewGuid(), status);
        Assert.Single(sent);
        Assert.Equal(status, result);
    }

    [Fact]
    public async Task A_toast_without_a_message_id_sends_once_unquoted()
    {
        var (sent, _) = await Send(null, HttpStatusCode.NotFound);
        Assert.Equal(JsonValueKind.Null, Assert.Single(sent).GetProperty("replyToId").ValueKind);
    }
}
