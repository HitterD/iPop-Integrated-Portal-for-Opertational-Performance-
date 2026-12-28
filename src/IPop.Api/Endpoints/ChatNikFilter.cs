using IPop.Application.Chat;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace IPop.Api.Endpoints;

/// Chat privacy for the /api/chat route groups (office rule: NIK is admin-only). When Chat:HideNik is on (the default) and the caller is not an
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

        // A handler may return Results.Ok(x), Results.Json(x), a Results<A, B> union (its Result is the one that was chosen), TypedResults, or (minimal
        // APIs allow it) a bare object: every one of them carries a value to check, or is a framework result without a body.
        var inner = result;
        while (inner is INestedHttpResult nested) inner = nested.Result;
        if (inner is IResult && inner is not IValueHttpResult && inner.GetType().Namespace != "Microsoft.AspNetCore.Http.HttpResults")
            return Refuse(http, inner.GetType(), "a custom IResult whose body cannot be inspected");
        var value = inner is IValueHttpResult v ? v.Value : inner is IResult ? null : inner;
        if (value is null) return result;

        var redacted = ChatNikRedaction.Apply(value, IPop.Api.Auth.CurrentUser.IdFromToken(http.User), http.User.FindFirst("nik")?.Value);
        if (redacted is null) return Refuse(http, value.GetType(), "reaches a NIK field but has no rule in ChatNikRedaction");
        if (ReferenceEquals(redacted, value)) return result;                       // carries no NIK at all
        return Results.Json(redacted, statusCode: (inner as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK);
    }

    private IResult Refuse(HttpContext http, Type type, string why)
    {
        log.LogError("Chat response of type {ResponseType} on {Route}: {Why}. Refused (500). Add a rule for it.", type.FullName, http.Request.Path, why);
        return Results.Json(new { code = "nik_redaction_missing", message = "This response can't be shown right now." }, statusCode: StatusCodes.Status500InternalServerError);
    }
}
