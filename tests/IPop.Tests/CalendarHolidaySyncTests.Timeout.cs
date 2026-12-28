using IPop.Api.Endpoints;
using IPop.Infrastructure.Calendar.Holidays;
using IPop.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using FakeServer = IPop.Tests.ExternalCalendarTests.FakeServer;

namespace IPop.Tests;

/// The server timeout must also cover reading the holiday feed. Syncs run one at a time, so a feed that sends the headers
/// and then stops would hold the daily sync and every "Sync now" behind it. All against a fake server on 127.0.0.1.
public partial class CalendarHolidaySyncTests
{
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task A_hanging_holiday_feed_times_out_and_the_waiting_Sync_now_gets_its_turn()
    {
        await using var server = await FakeServer.StartAsync();
        using var t = new TestDb();
        await using var services = HolidayServices(t, server, ClientTimeout);
        var worker = new HolidaySyncWorker(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<ILogger<HolidaySyncWorker>>());
        using var adminScope = services.CreateScope();

        using var stop = new CancellationTokenSource();
        var daily = worker.RunOnceAsync(stop.Token);
        var syncNow = adminScope.ServiceProvider.GetRequiredService<HolidaySyncService>().SyncAsync(stop.Token, "100");
        var both = Task.WhenAll(daily, syncNow);
        var finished = await Task.WhenAny(both, Task.Delay(Watchdog)) == both;
        if (!finished) await stop.CancelAsync();   // frees the process-wide gate for the other tests
        Assert.True(finished, "the holiday sync is still waiting for the hanging answer");

        Assert.False(await daily);
        Assert.Equal((false, "Google did not answer in time."), ((await syncNow).Ok, (await syncNow).Error));
        var status = await HolidaySyncService.StatusAsync(t.Verify(), default);
        Assert.Equal(("Google did not answer in time.", (DateTime?)null), (status.LastError, status.LastSyncedAt));
    }

    [Fact]
    public async Task Shutting_down_during_a_hanging_holiday_feed_is_not_recorded_as_a_timeout()
    {
        await using var server = await FakeServer.StartAsync();
        using var t = new TestDb();
        await using var services = HolidayServices(t, server, TimeSpan.FromSeconds(30));
        using var scope = services.CreateScope();

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var sync = scope.ServiceProvider.GetRequiredService<HolidaySyncService>().SyncAsync(stop.Token);
        Assert.True(await Task.WhenAny(sync, Task.Delay(Watchdog)) == sync, "shutdown did not stop the sync");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync);
        Assert.Equal(HolidaySyncStatus.Never, await HolidaySyncService.StatusAsync(t.Verify(), default));
    }

    /// The real registration (AddExternalCalendar), only with its own timeout and trust for the fake server's certificate.
    private static ServiceProvider HolidayServices(TestDb t, FakeServer server, TimeSpan timeout)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Calendar:HolidayIcsUrl"] = server.Url + "/holidays/hang.ics" }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new IPopDbContext(t.Options));
        services.AddExternalCalendar(config, outboundWorkers: false);
        services.AddHttpClient<HolidaySyncService>(c => c.Timeout = timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.Thumbprint == server.Thumbprint,
            });
        return services.BuildServiceProvider();
    }
}
