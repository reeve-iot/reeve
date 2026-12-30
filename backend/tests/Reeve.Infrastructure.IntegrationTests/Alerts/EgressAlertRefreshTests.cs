using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class EgressAlertRefreshTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private static AlertRaiseRequest Denial(string host) => new(
        AlertFingerprint.Create(AlertKindCatalog.All["egress.denied"], new Dictionary<string, string?>
        {
            ["subsystem"] = "core:webhook", ["host"] = host, ["port"] = "443",
        }), IssueSeverity.Error, new AlertPayload("m", null, null, null, null), T0);

    [Fact]
    public async Task A_refresh_replaces_the_set_with_the_active_egress_alerts_in_the_table()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var active = Denial("open.example");
        var cleared = Denial("cleared.example");
        await store.RaiseAsync(active);
        await store.RaiseAsync(cleared);
        await store.ClearAsync(cleared.Fingerprint.Hash, T0.AddMinutes(1));
        var open = new OpenEgressAlerts();
        var gone = Denial("gone.example");
        open.MarkOpen(gone.Fingerprint);
        var remembered = new FakeConfigView<OpenAlertState>();
        var service = new EgressAlertClearService(open, Substitute.For<IAlertRegistry>(),
            remembered, NullLogger<EgressAlertClearService>.Instance);

        service.Refresh();
        open.Contains(gone.Fingerprint).Should().BeTrue("a view that is not loaded changes nothing");
        remembered.Publish(AlertsConfigGroup.Build(await AlertsConfigGroup.LoadAsync(db, CancellationToken.None)));
        var late = Denial("late.example");
        open.MarkOpen(late.Fingerprint);
        service.Refresh();

        open.Contains(active.Fingerprint).Should().BeTrue();
        open.Contains(cleared.Fingerprint).Should().BeFalse();
        open.Contains(gone.Fingerprint).Should().BeFalse("an alert the table no longer holds as active leaves the set");
        open.Contains(late.Fingerprint).Should().BeTrue("an alert opened after the state was loaded is not lost");
    }
}
