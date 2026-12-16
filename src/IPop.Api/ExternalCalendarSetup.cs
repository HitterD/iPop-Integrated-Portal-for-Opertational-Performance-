using IPop.Infrastructure.Calendar.External;

namespace IPop.Api.Endpoints;

/// Connected calendars (#110) wiring, kept out of Program.cs (near its size limit): HttpClients, secrets, the sync
/// service, the worker (only with Workers:Outbound) and the endpoints.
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
        if (outboundWorkers) services.AddHostedService<ExternalCalendarSyncWorker>();
        // The anonymous ICS feed: 30 fetches a minute per client address (Outlook polls every few minutes).
        services.AddRateLimiter(o => o.AddPolicy(CalendarIcsEndpoints.RateLimitPolicy, http =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) })));
        return services;
    }

    public static IEndpointRouteBuilder MapExternalCalendar(this IEndpointRouteBuilder app)
    {
        app.MapExternalCalendarAccounts();
        app.MapGoogleCalendarConnect();
        app.MapCalendarIcs();
        return app;
    }
}
