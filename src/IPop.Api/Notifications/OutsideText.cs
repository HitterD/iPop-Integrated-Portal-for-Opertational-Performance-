using IPop.Application.Notifications;

namespace IPop.Api.Notifications;

/// Hides typed passcodes in what the iPop Notifier reads (every client outside iPop, InAppClient). One filter per module says
/// which texts of which DTO; the DTO type and the status stay the same. The web app, the Android app and stored data keep every word.
internal static class OutsideText
{
    public static async ValueTask<object?> FilterAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next, Func<object, object?> hide)
    {
        var result = await next(ctx);
        if (InAppClient.Is(ctx.HttpContext) || result is not IValueHttpResult { Value: { } value } || hide(value) is not { } hidden) return result;
        return (result as IStatusCodeHttpResult)?.StatusCode is { } status and not StatusCodes.Status200OK ? Results.Json(hidden, statusCode: status) : Results.Ok(hidden);
    }

    /// One line, like a title.
    public static string Line(string? s) => PasscodeMask.Title(s);
    public static string? Text(string? s) => s is null ? null : PasscodeMask.TextOrHtml(s);
    public static List<T> All<T>(IEnumerable<T> items, Func<T, T> hide) => items.Select(hide).ToList();
}
