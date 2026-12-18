using IPop.Application.Chat;
using Microsoft.Extensions.Options;

namespace IPop.Api.Endpoints;

/// Chat privacy for the /api/chat route group (office rule: NIK is admin-only). When Chat:HideNik is on (the default) and the caller is not an
/// Admin, every NIK in a response is blanked except the caller's own, and a response whose type reaches a NIK field without a rule in
/// ChatNikRedaction is refused (fail closed: a new DTO must get a rule). An admin, or the switch off: the response passes through untouched.
/// Requests that look a person up by NIK are refused inside the endpoints (/users/{key}), with the answer a missing user gets.
public sealed class ChatNikFilter(IOptions<ChatPrivacyOptions> options, ILogger<ChatNikFilter> log) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var result = await next(ctx);
        if (!options.Value.HideNik || http.User.IsInRole("Admin")) return result;
        // A handler may return a Results.Ok(x), a Results.Json(x) or (minimal APIs allow it) a bare object: all three carry a value to check.
        var value = result is IValueHttpResult v ? v.Value : result is IResult ? null : result;
        if (value is null) return result;

        var me = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
        var redacted = ChatNikRedaction.Apply(value, me, http.User.FindFirst("nik")?.Value);
        if (redacted is null)
        {
            log.LogError("Chat response of type {ResponseType} on {Route} reaches a NIK field but has no rule in ChatNikRedaction: refused (500). Add a rule for it.",
                value.GetType().FullName, http.Request.Path);
            return Results.Json(new { code = "nik_redaction_missing", message = "This response can't be shown right now." }, statusCode: StatusCodes.Status500InternalServerError);
        }
        if (ReferenceEquals(redacted, value)) return result;                       // carries no NIK at all
        return Results.Json(redacted, statusCode: (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK);
    }
}
