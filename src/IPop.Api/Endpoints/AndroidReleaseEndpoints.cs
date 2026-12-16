using IPop.Api.AppReleases;
using IPop.Core.Entities;
using IPop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IPop.Api.Endpoints;

public sealed record AndroidReleaseDto(string Payload, string Sig);

/// Android self-update, server side (docs/android-release.md):
///   GET /api/app/android/release  : signed manifest for the caller's channel. Anonymous; a valid bearer whose NIK is a
///                                   pilot gets the pilot manifest when it is newer than stable, everyone else stable.
/// Admin side (pilots, status) is in AndroidReleaseAdminEndpoints. /api/app/android/latest (PushEndpoints) is unchanged
/// for apps up to 2.1.0.
public static class AndroidReleaseEndpoints
{
    public static IEndpointRouteBuilder MapAndroidRelease(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/app/android/release", async (HttpContext http, IConfiguration cfg, IPopDbContext db, CancellationToken ct) =>
        {
            // Per person, so never cached by a proxy or the phone.
            http.Response.Headers.CacheControl = "no-store";
            var state = AndroidReleaseState.Read(AndroidReleaseState.PathOf(cfg));
            if (state is null) return Results.NotFound();
            var pilot = state.Pilot is not null && await IsPilotAsync(db, http.User.FindFirst("nik")?.Value, ct);
            var m = state.For(pilot);
            return Results.Ok(new AndroidReleaseDto(m.Payload, m.Sig));
        }).AllowAnonymous();

        return app.MapAndroidReleaseAdmin();
    }

    internal static Task<bool> IsPilotAsync(IPopDbContext db, string? nik, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(nik) ? Task.FromResult(false)
            : db.AppReleasePilots.AsNoTracking().AnyAsync(p => p.App == AppReleasePilot.Android && p.Nik == nik, ct);
}
