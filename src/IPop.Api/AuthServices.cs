using IPop.Application.Auth;
using IPop.Infrastructure.Auth;

namespace IPop.Api;

/// Sign-in services, registered here (not inline in Program) so the /connect/token integration tests build the
/// exact production wiring: #142's per-app throttle passed every unit test with a hand-made instance while the
/// process-wide one it used in production never blocked anything (SsoPasswordGrantThrottleTests).
public static class AuthServices
{
    public static IServiceCollection AddIPopAuth(this IServiceCollection services, IConfiguration config)
    {
        services.AddScoped<IPasswordHasher, Argon2PasswordHasher>();
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddScoped<IAuthWorkflow, AuthWorkflow>();
        // One per process (AuthWorkflow is scoped): wrong passwords per (app, account) from the OIDC password grant.
        services.AddSingleton(sp => new ClientLoginAttempts(sp.GetService<TimeProvider>()));
        // Per-address sign-in throttle (30 failures / 15 min, any accounts). ALWAYS registered so the login endpoint can bind
        // it (an unregistered optional class parameter made ASP.NET fail to infer the parameter and crash-looped staging); it is
        // a no-op unless Auth:LoginThrottle:Enabled is true: behind the proxy every user shares one remote address until the
        // client-IP chain is verified, so enabling it blindly would lock out the whole office.
        services.AddSingleton(new LoginThrottle(
            config.GetValue("Auth:LoginThrottle:Enabled", false)
                ? config.GetValue("Auth:LoginThrottle:FailuresPerWindow", 30)
                : int.MaxValue,
            TimeSpan.FromMinutes(15)));
        return services;
    }
}
