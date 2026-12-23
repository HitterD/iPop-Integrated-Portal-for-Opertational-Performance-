using IPop.Application.Mail;
using IPop.Application.Notifications;

namespace IPop.Api.Notifications;

/// Mail as the iPop Notifier reads it (outside iPop, InAppClient): typed passcodes are hidden in the subject, the body and the
/// list lines. The web app, the Android app and the stored mail keep every word. Inside MailNikFilter, and with the same DTO
/// types, so its NIK rules see what they always saw.
public sealed class OutsideMailFilter(IMailService mails) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        if (InAppClient.Is(http)) return await next(ctx);

        for (var i = 0; i < ctx.Arguments.Count; i++)
            if (ctx.Arguments[i] is ComposeMailRequest { InReplyToId: { } parent } reply && IPop.Api.Auth.CurrentUser.IdFromToken(http.User) is { } me
                && await mails.GetAsync(me, parent, http.RequestAborted) is { } original)
                ctx.Arguments[i] = WithOriginalQuote(reply, original);

        var result = await next(ctx);
        return (result as IValueHttpResult)?.Value switch
        {
            MailDetailDto m => Results.Ok(Hide(m)),
            PagedResult<MailSummaryDto> p => Results.Ok(p with { Items = p.Items.Select(Hide).ToList() }),
            _ => result,
        };
    }

    internal static MailDetailDto Hide(MailDetailDto m)
    {
        var body = m.IsHtml ? PasscodeMask.Html(m.Body) : PasscodeMask.Body(m.Body);
        // The plain text has no lines or cells left to go by, so it is made from the hidden body again.
        var text = m.BodyText is null ? null : PasscodeMask.Body(m.IsHtml && body != m.Body ? IPop.Infrastructure.Mail.MailHtml.ToPlainText(body) : m.BodyText);
        return m with
        {
            Subject = PasscodeMask.Title(m.Subject), Body = body, BodyText = text,
            Signature = m.Signature is null ? null : PasscodeMask.Html(m.Signature),
        };
    }

    internal static MailSummaryDto Hide(MailSummaryDto m) => m with { Subject = PasscodeMask.Title(m.Subject), Snippet = PasscodeMask.Body(m.Snippet) };

    /// The Notifier builds "Re: ..." and the quote from the mail it was given, so from the hidden text. The people who get the
    /// reply must get the original: what we handed out is replaced by what it was made from.
    internal static ComposeMailRequest WithOriginalQuote(ComposeMailRequest reply, MailDetailDto original)
    {
        var given = Hide(original);
        if (given.Body != original.Body && given.Body.Length > 0 && reply.Body?.LastIndexOf(given.Body, StringComparison.Ordinal) is >= 0 and var at)
            reply = reply with { Body = string.Concat(reply.Body.AsSpan(0, at), original.Body, reply.Body.AsSpan(at + given.Body.Length)) };
        if (given.Subject != original.Subject && reply.Subject?.EndsWith(given.Subject, StringComparison.Ordinal) == true)
            reply = reply with { Subject = reply.Subject[..^given.Subject.Length] + original.Subject };
        return reply;
    }
}
