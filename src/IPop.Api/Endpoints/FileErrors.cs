using IPop.Application.Files;

namespace IPop.Api.Endpoints;

/// <summary>
/// JSON bodies for NAS failures on /api/files (BIGIS #55). <c>code</c> keeps its old values for existing
/// clients; <c>reason</c> is the <see cref="NasFailures.Code"/> of the cause (bad_credentials, ip_blocked,
/// unreachable, …) so the page can say what went wrong. Messages are ours, never exception names.
/// </summary>
public static class FileErrors
{
    /// <summary>401: the user must sign in to this NAS (again).</summary>
    public static IResult Auth(SynoException ex) =>
        Results.Json(new { code = "synology_credential_required", reason = ex.FailureCode, message = ex.Message }, statusCode: 401);

    /// <summary>502: the NAS refused, failed or did not answer.</summary>
    public static IResult Nas(SynoException ex) =>
        Results.Json(new { code = "synology_error", reason = ex.FailureCode, message = ex.Message, cause = ex.Cause }, statusCode: 502);

    /// <summary>
    /// Safety net for the /api/files group: a NAS timeout or transport error that escaped the service
    /// becomes a structured 502 "unreachable" instead of a 500 (B6).
    /// </summary>
    public static async ValueTask<object?> TransportFilter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try { return await next(ctx); }
        catch (Exception ex) when (IPop.Infrastructure.Files.SynologyAuth.IsTransport(ex, ctx.HttpContext.RequestAborted))
        {
            return Nas(new SynoException(NasFailures.Message("unreachable"), failure: NasFailure.Unreachable));
        }
    }

    /// <summary>400 from a credential check: the reason says why the NAS did not take it.</summary>
    public static IResult Credential(CredentialCheck r) =>
        Results.Json(new { code = "synology_auth_failed", reason = r.Code, message = r.Error }, statusCode: 400);
}
