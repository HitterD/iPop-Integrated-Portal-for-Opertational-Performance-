using IPop.Application.Mail;
using Microsoft.Extensions.Options;

namespace IPop.Api.Endpoints;

/// Mail privacy for a route group (office rule: NIK is admin-only). When Mail:HideNik is on and the caller is not an Admin:
/// requests that address a person by NIK (compose To/Cc/Bcc, drafts, group members, the senderNik filter) are refused
/// with the same "unknown person" answer as a missing user, and every NIK in the response is blanked except the caller's
/// own. Off, or for an admin: the request passes through untouched.
public sealed class MailNikFilter(IOptions<MailPrivacyOptions> options, ILogger<MailNikFilter> log) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        if (!options.Value.HideNik || http.User.IsInRole("Admin")) return await next(ctx);

        if (SendsNikKeys(ctx) || MailNikRedaction.IsNikKey(http.Request.Query["senderNik"].ToString()))
            return Results.Json(new { code = "recipient_not_found", message = "One or more recipients don't exist or are no longer active. Remove them and try again." }, statusCode: StatusCodes.Status422UnprocessableEntity);

        var result = await next(ctx);
        var me = IPop.Api.Auth.CurrentUser.IdFromToken(http.User);
        if (result is IStatusCodeHttpResult { StatusCode: not (null or 200) } || result is not IValueHttpResult { Value: { } value }) return result;
        // Fail closed: a response that reaches a NIK field without a redaction rule is never sent (a new DTO must get a rule).
        if (MailNikRedaction.Apply(value, me) is { } redacted) return Results.Ok(redacted);
        log.LogError("Mail response of type {ResponseType} on {Route} reaches a NIK field but has no rule in MailNikRedaction: refused (500). Add a rule for it.",
            value.GetType().FullName, http.Request.Path);
        return Results.Json(new { code = "nik_redaction_missing", message = "This response can't be shown right now." }, statusCode: StatusCodes.Status500InternalServerError);
    }

    private static bool SendsNikKeys(EndpointFilterInvocationContext ctx)
    {
        foreach (var arg in ctx.Arguments)
            switch (arg)
            {
                case ComposeMailRequest c when MailNikRedaction.HasNikKeys((c.To ?? []).Concat(c.Cc ?? []).Concat(c.Bcc ?? [])): return true;
                case MailGroupEndpoints.SaveMailGroupRequest g when MailNikRedaction.HasNikKeys(g.Niks): return true;
            }
        return false;
    }
}
