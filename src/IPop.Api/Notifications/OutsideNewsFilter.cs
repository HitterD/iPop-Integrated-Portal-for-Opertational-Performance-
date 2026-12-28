using IPop.Api.Endpoints;
using IPop.Application.News;
using IPop.Application.Notifications;

namespace IPop.Api.Notifications;

/// News and memos: title, summary, article and comments. ContentVersion, acknowledgement and approval are untouched: the reader
/// acknowledges the version that was published, not a copy.
public static class OutsideNewsFilter
{
    public static ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) => OutsideText.FilterAsync(ctx, next, Hide);

    private static object? Hide(object value) => value switch
    {
        NewsDetailDto n => Hide(n),
        PagedResult<NewsSummaryDto> p => p with { Items = OutsideText.All(p.Items, n => n with { Title = OutsideText.Line(n.Title), Summary = PasscodeMask.Body(n.Summary) }) },
        NewsEndpoints.DiscussionDto d => d with { Comments = OutsideText.All(d.Comments, c => c with { Body = OutsideText.Text(c.Body)! }) },
        _ => null,
    };

    internal static NewsDetailDto Hide(NewsDetailDto n) => n with
    {
        Title = OutsideText.Line(n.Title),
        Body = n.BodyFormat == "html" ? PasscodeMask.Html(n.Body) : OutsideText.Text(NotificationPlainText.Of(n.Body))!,   // the Notifier prints it as text
        RejectionReason = OutsideText.Text(n.RejectionReason),
        Audits = OutsideText.All(n.Audits, a => a with { Detail = OutsideText.Text(a.Detail) }),
    };
}
