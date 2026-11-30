using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;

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
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var open = new OpenTlsRejections();
        var gone = Rejection("gone.example");
        open.MarkOpen("secret-provider:home-bao", "gone.example", gone.Fingerprint.Hash);
        var service = new TlsRejectionClearService(open, Substitute.For<IAlertRegistry>(),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<TlsRejectionClearService>.Instance);

        await service.RefreshAsync(CancellationToken.None);

        open.Contains("secret-provider:home-bao", "open.example", active.Fingerprint.Hash).Should().BeTrue();
        open.Contains("secret-provider:home-bao", "cleared.example", cleared.Fingerprint.Hash).Should().BeFalse();
        open.Contains("secret-provider:home-bao", "gone.example", gone.Fingerprint.Hash).Should().BeFalse("an alert the table no longer holds as active leaves the set");
    }
}
