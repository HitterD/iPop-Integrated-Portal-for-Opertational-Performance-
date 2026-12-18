using IPop.Application.Auth;
using IPop.Infrastructure.Projects;
using Microsoft.Extensions.Logging;

namespace IPop.Infrastructure.Persistence;

/// What runs after the migrations, in every environment (`--migrate-only` Job on k3s, Development startup).
/// Production gets reference data and the create-only admin bootstrap. Demo data (DevSeed) runs only
/// when the host is Development.
public static class StartupSeed
{
    public static async Task RunAsync(IPopDbContext db, IPasswordHasher hasher, string? adminPassword,
        bool isDevelopment, ILogger logger, CancellationToken ct = default)
    {
        await ReferenceSeed.EnsureAsync(db, ct);
        await AdminBootstrap.EnsureAsync(db, hasher, adminPassword, logger, ct);
        await BuiltInProjectTemplates.EnsureSeededAsync(db, ct);   // idempotent, by fixed id
        await ProjectStatusSetService.EnsureSeededAsync(db, ct);   // Simple / Standard / Approval, idempotent, by fixed id
        if (isDevelopment) await DevSeed.EnsureSeededAsync(db, isDevelopment, ct);
    }
}
