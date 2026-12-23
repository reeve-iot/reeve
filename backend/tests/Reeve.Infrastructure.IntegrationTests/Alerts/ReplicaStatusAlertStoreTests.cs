using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using NSubstitute;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class ReplicaStatusAlertStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);

    private static IServiceScopeFactory Scopes(ReeveDbContext db) =>
        new ServiceCollection().AddSingleton(db).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private static AlertRaiseRequest Raise(string kind, Dictionary<string, string?> parameters, IssueSeverity severity) =>
        new(AlertFingerprint.Create(AlertKindCatalog.All[kind], parameters), severity, new AlertPayload("message", null, null, null, null), T0);

    [Fact]
    public async Task Open_alerts_of_the_asked_kinds_are_listed_and_resolved_or_other_kinds_are_not()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var registry = new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>());
        var refused = Raise("configuration.invalid", new() { ["feature"] = "egress", ["replica"] = "reeve-1" }, IssueSeverity.Error);
        var gone = Raise("configuration.invalid", new() { ["feature"] = "egress", ["replica"] = "reeve-2" }, IssueSeverity.Error);
        var other = Raise("workload.volumes_awaiting_decision", new() { ["volumeId"] = "v1" }, IssueSeverity.Warning);
        foreach (var request in new[] { refused, gone, other })
            await registry.RaiseAsync(request);
        await registry.ClearAsync(gone.Fingerprint.Hash, T0.AddSeconds(1));

        var open = await new EfOpenAlertReader(Scopes(db)).ListOpenAsync(["configuration.invalid"]);

        var alert = open.Should().ContainSingle().Subject;
        alert.Fingerprint.Should().Be(refused.Fingerprint.Hash);
        alert.Parameters["replica"].Should().Be("reeve-1");
    }

    [Fact]
    public async Task Instance_names_resolve_for_instances_that_exist_and_omit_deleted_ones()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instance = Guid.NewGuid();
        db.SeedPluginInstance(instance);

        var names = await new EfPluginInstanceNames(Scopes(db)).ResolveAsync([instance, Guid.NewGuid()]);

        names.Keys.Should().Equal(instance);
        names[instance].Should().NotBeNullOrWhiteSpace();
    }
}
