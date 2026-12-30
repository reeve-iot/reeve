using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.HealthAlerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.HealthAlerts;

[Collection("InfrastructureIntegration")]
public sealed class AlertMaintenanceCheckTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly CommandCounter commands = new();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly FakeConfigView<OpenAlertState> openAlerts = new();

    [Fact]
    public async Task The_table_is_touched_only_once_the_next_snooze_has_ended()
    {
        var name = $"alert_maintenance_{Guid.NewGuid():N}";
        await using var seed = await TestDbContextFactory.CreateAsync(name);
        var store = new EfAlertRegistry(seed, Substitute.For<IAlertChangeNotifier>());
        var fingerprint = AlertFingerprint.Create(
            AlertKindCatalog.All["configuration.pending"], new Dictionary<string, string?> { ["feature"] = "egress" });
        await store.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Warning, new AlertPayload("m", null, null, null, null), T0));
        await store.SnoozeAsync(fingerprint.Hash, TimeSpan.FromHours(1), null, null, T0);
        await using var db = TestDbContextFactory.Create(name, ensureFresh: false, interceptors: [commands]);
        var check = new AlertMaintenanceCheck(new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()), openAlerts, clock);
        clock.UtcNow.Returns(T0.AddMinutes(30));

        await check.RunAsync(CancellationToken.None);
        openAlerts.Publish(AlertsConfigGroup.Build(await AlertsConfigGroup.LoadAsync(seed, CancellationToken.None)));
        await check.RunAsync(CancellationToken.None);

        commands.Total.Should().Be(0);

        clock.UtcNow.Returns(T0.AddHours(2));
        await check.RunAsync(CancellationToken.None);

        (await seed.AlertSuppressions.AsNoTracking().CountAsync()).Should().Be(0);
    }
}
