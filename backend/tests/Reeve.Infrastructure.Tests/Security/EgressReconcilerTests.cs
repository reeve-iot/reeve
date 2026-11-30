using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressReconcilerTests
{
    [Fact]
    public void Build_omits_malformed_database_rows_and_keeps_valid_ones()
    {
        var malformed = new EgressAllowlistEntry(Guid.NewGuid(), EgressAllowlistEntryKind.IpAddress,
            "not-an-address", true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var valid = new EgressAllowlistEntry(Guid.NewGuid(), EgressAllowlistEntryKind.Host,
            "row.example", true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var state = EgressAllowlistSnapshot.Build([malformed, valid], NullLogger.Instance);

        state.AllowedHostPatterns.Should().ContainSingle(pattern => pattern.MatchesHost("row.example"));
        state.AllowedAddresses.Should().BeEmpty();
    }

    [Fact]
    public async Task A_managed_egress_feature_never_reads_the_database_and_installs_nothing()
    {
        var provider = new EgressAllowlistProvider();
        var reconciler = new EgressReconciler(null!, provider, new ManagedFeatureSet([FeatureKeys.Egress]), NullLogger<EgressReconciler>.Instance);

        var result = await reconciler.ReconcileAsync(null!, CancellationToken.None);

        result.Deferred.Should().BeNull();
        provider.Current.Should().BeSameAs(EgressAllowlistSnapshot.Empty);
    }

    [Fact]
    public async Task An_accepted_install_replaces_the_snapshot()
    {
        var provider = new EgressAllowlistProvider();
        var state = new EgressAllowlistSnapshot([], [], new HashSet<IPAddress>());
        var reconciler = Reconciler(provider);
        var generations = new FakeGenerationStore();
        var generation = generations.Publish((EgressReconciler.Type, state));

        await reconciler.ResultOf(state).Deferred!(generation, CancellationToken.None);

        provider.Current.Should().BeSameAs(state);
    }

    [Fact]
    public async Task A_late_install_from_an_older_generation_is_refused()
    {
        var provider = new EgressAllowlistProvider();
        var oldState = new EgressAllowlistSnapshot([], [], new HashSet<IPAddress>());
        var newState = new EgressAllowlistSnapshot([], [], new HashSet<IPAddress> { IPAddress.Loopback });
        var reconciler = Reconciler(provider);
        var generations = new FakeGenerationStore();
        var oldGeneration = generations.Publish((EgressReconciler.Type, oldState));
        var newGeneration = generations.Publish((EgressReconciler.Type, newState));

        await reconciler.ResultOf(newState).Deferred!(newGeneration, CancellationToken.None);
        await reconciler.ResultOf(oldState).Deferred!(oldGeneration, CancellationToken.None);

        provider.Current.Should().BeSameAs(newState);
    }

    private static EgressReconciler Reconciler(EgressAllowlistProvider provider) =>
        new(null!, provider, ManagedFeatureSet.None, NullLogger<EgressReconciler>.Instance);
}
