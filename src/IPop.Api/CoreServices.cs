using IPop.Api.Endpoints;
using Microsoft.Extensions.Caching.Memory;

namespace IPop.Api;

/// Services that endpoints need regardless of configuration. Keep these out of optional branches such as
/// <c>SsoSetup.AddIPopSso</c>: with <c>Oidc:Enabled=false</c> (staging) an unregistered <see cref="IMemoryCache"/>
/// made the OnlyOffice endpoints fail to build and the API crash on startup (9404a5a1).
public static class CoreServices
{
    public static IServiceCollection AddIPopCoreServices(this IServiceCollection services)
    {
        services.AddMemoryCache();   // OnlyOffice doc keys / SSO pending requests
        services.AddScoped<KeptEdits>();
        services.AddHttpClient<OnlyOfficeCommands>();
        return services;
    }
}
