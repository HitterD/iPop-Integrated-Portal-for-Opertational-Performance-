using IPop.Infrastructure.Calendar.External;

namespace IPop.Api.Endpoints;

/// Connected calendars (#110) wiring, kept out of Program.cs (near its size limit): HttpClients, secrets, the sync
/// service, the workers (only with Workers:Outbound: connected calendars + the daily public-holiday sync) and the endpoints.
public static class ExternalCalendarSetup
{
    public static IServiceCollection AddExternalCalendar(this IServiceCollection services, IConfiguration config, bool outboundWorkers)
    {
        services.AddMemoryCache();
        services.AddSingleton(ExternalCalendarOptions.From(config));
        services.AddSingleton<ExternalCalendarSecrets>();
        services.AddHttpClient<ICalDavClient, HttpCalDavClient>(c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.MaxResponseContentBufferSize = 32 * 1024 * 1024;
            })
            // Redirects are followed by hand, only on the configured host (see HttpCalDavClient).
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<IGoogleCalendarClient, HttpGoogleCalendarClient>(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<ExternalCalendarSync>();
        // "On leave today · back …" from Admin event types (#206): the person page now, Chat presence later.
        services.AddScoped<IPop.Infrastructure.Calendar.ICalendarLeaveService, IPop.Infrastructure.Calendar.CalendarLeaveLookup>();
        if (outboundWorkers) services.AddHostedService<ExternalCalendarSyncWorker>();
        // Google's public "Hari libur di Indonesia" calendar → CompanyHolidays, daily (Admin → Holidays has Sync now too).
        services.AddHttpClient<IPop.Infrastructure.Calendar.Holidays.HolidaySyncService>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        });
        if (outboundWorkers) services.AddHostedService<IPop.Infrastructure.Calendar.Holidays.HolidaySyncWorker>();
        // The anonymous ICS feed: 30 fetches a minute per client address (Outlook polls every few minutes).
        services.AddRateLimiter(o => o.AddPolicy(CalendarIcsEndpoints.RateLimitPolicy, http =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                IcsPartitionKey(http),
                _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) })));
        return services;
    }

    /// The browser's own address behind Zoraxy + Traefik (Notifier:TrustedProxies, same rule as Program.cs), so the
    /// whole company never shares one bucket; falls back to the peer address.
    public static string IcsPartitionKey(HttpContext http) =>
        IPop.Api.Notifier.ClientAddress.Of(http, http.RequestServices.GetRequiredService<IConfiguration>())
        ?? http.Connection.RemoteIpAddress?.ToString() ?? "anon";

    public static IEndpointRouteBuilder MapExternalCalendar(this IEndpointRouteBuilder app)
    {
        app.MapExternalCalendarAccounts();
        // Google sign-in (start + callback) is deliberately not mapped: no new connection and no reconnect (owner, 29 Dec 2026).
        // Accounts already stored stay until their owner disconnects them.
        app.MapCalendarIcs();
        return app;
    }
}
