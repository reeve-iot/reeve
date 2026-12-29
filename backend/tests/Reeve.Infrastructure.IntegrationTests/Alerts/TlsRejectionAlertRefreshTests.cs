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
public sealed class TlsRejectionAlertRefreshTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private static AlertRaiseRequest Rejection(string host, string issuer = "CN=CA") => new(
        AlertFingerprint.Create(AlertKindCatalog.All["tls.certificate_rejected"], new Dictionary<string, string?>
        {
            ["subsystem"] = "secret-provider:home-bao", ["host"] = host, ["issuer"] = issuer,
        }), IssueSeverity.Error, new AlertPayload("m", null, null, null, null), T0);

    [Fact]
    public async Task A_refresh_replaces_the_set_with_the_active_rejections_in_the_table()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var active = Rejection("open.example");
        var cleared = Rejection("cleared.example");
        await store.RaiseAsync(active);
        await store.RaiseAsync(cleared);
        await store.ClearAsync(cleared.Fingerprint.Hash, T0.AddMinutes(1));
        var open = new OpenTlsRejections();
        var gone = Rejection("gone.example");
        open.MarkOpen("secret-provider:home-bao", "gone.example", gone.Fingerprint.Hash);
        var remembered = new FakeConfigView<OpenAlertState>();
        var service = new TlsRejectionClearService(open, Substitute.For<IAlertRegistry>(),
            remembered, NullLogger<TlsRejectionClearService>.Instance);

        service.Refresh();
        open.Contains("secret-provider:home-bao", "gone.example", gone.Fingerprint.Hash).Should().BeTrue("a view that is not loaded changes nothing");
        remembered.Publish(AlertsConfigGroup.Build(await AlertsConfigGroup.LoadAsync(db, CancellationToken.None)));
        var late = Rejection("late.example");
        open.MarkOpen("secret-provider:home-bao", "late.example", late.Fingerprint.Hash);
        service.Refresh();

        open.Contains("secret-provider:home-bao", "open.example", active.Fingerprint.Hash).Should().BeTrue();
        open.Contains("secret-provider:home-bao", "cleared.example", cleared.Fingerprint.Hash).Should().BeFalse();
        open.Contains("secret-provider:home-bao", "gone.example", gone.Fingerprint.Hash).Should().BeFalse("an alert the table no longer holds as active leaves the set");
        open.Contains("secret-provider:home-bao", "late.example", late.Fingerprint.Hash).Should().BeTrue("an alert opened after the state was loaded is not lost");
    }
}
