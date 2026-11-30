using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class DeviceReportRejectionAlertsStoreTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 11, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("0x00124b0022aa0001")]
    [InlineData("0F8FAD5BD9CB469F8E1B4F5E9D2A4C11")]
    public async Task After_a_restart_the_next_accepted_report_clears_the_alert_the_earlier_process_raised(string sourceId)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);
        await using var services = Services(db.Database.GetConnectionString()!);
        await Alerts(services, instance).RejectedAsync(sourceId, "switch.channels", "channel numbers must be unique within a device", CancellationToken.None);
        (await OpenAsync(db)).Should().ContainSingle();

        await Alerts(services, instance).ClearAsync(sourceId, CancellationToken.None);

        (await OpenAsync(db)).Should().BeEmpty();
    }

    private static DeviceReportRejectionAlerts Alerts(ServiceProvider services, Guid instance)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        return new DeviceReportRejectionAlerts(instance, Registry(scopes, instance), new EfOpenAlertReader(scopes),
            services.GetRequiredService<ISystemClock>(), NullLogger.Instance);
    }

    private static PluginIssueRegistry Registry(IServiceScopeFactory scopes, Guid instance)
        => new(instance, scopes, scopes.CreateScope().ServiceProvider.GetRequiredService<ISystemClock>(), NullLogger.Instance);

    private static Task<List<AlertRow>> OpenAsync(ReeveDbContext db)
        => db.AlertRows.AsNoTracking().Where(row => row.Kind == "plugin.issue" && row.State == AlertState.Open).ToListAsync();

    private static ServiceProvider Services(string connection)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        var services = new ServiceCollection();
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connection).Options));
        services.AddLogging();
        services.AddAlertStore();
        services.AddSingleton(clock);
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        return services.BuildServiceProvider();
    }
}
