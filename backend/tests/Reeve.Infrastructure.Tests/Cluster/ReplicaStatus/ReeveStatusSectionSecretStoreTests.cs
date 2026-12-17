using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Tests.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReeveStatusSectionSecretStoreTests : IDisposable
{
    private const string Hanging = "vault:kv/app#hanging";

    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static ReeveStatusSection SectionOver(IAppliedSnapshotDeclarations declarations)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("reeve-0");
        var plugins = Substitute.For<IPluginFaultSnapshot>();
        plugins.StandingFaults().Returns([]);
        plugins.WaitingForSecret().Returns([]);
        plugins.HealthAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<PluginInstanceHealthStatus>());
        var safeMode = Substitute.For<ISafeModeState>();
        safeMode.IsActive.Returns(true);
        safeMode.Reason.Returns("3 consecutive boot failures");
        return new ReeveStatusSection(
            new ReplicaProcessIdentity(replica), safeMode, plugins, new PluginStartupState(), Substitute.For<ISecretProviderRegistry>(),
            new SecretProviderHealthSnapshot(), new SecretDiagnosticsSnapshot(), new HeldUnitKinds(),
            new Reeve.Infrastructure.Configuration.Managed.ManagedConfigurationReporter(TimeProvider.System), declarations,
            new Reeve.Infrastructure.Plugins.PoolAbsenceRule(new Reeve.Infrastructure.Plugins.PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])), new Reeve.Tests.Shared.FixedPoolAssignments(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), TimeProvider.System, Reeve.Tests.Shared.StartedHosts.StartedNow(TimeProvider.System)),
            new Reeve.Infrastructure.Plugins.Pools.LocalHostedPools(NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPlacements>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginInstanceManager>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginAssemblyChangeStore>()),
            new Reeve.Tests.Shared.FixedPoolClientFaults());
    }

    private async Task BootHangingAsync()
    {
        harness.Resolver.Hanging.Add(Hanging);
        harness.Declare($$"""{ "Name": "a", "Token_REF": "{{Hanging}}" }""");
        harness.Boot();
        await harness.ValidateAsync();
    }

    [Fact]
    public async Task A_secret_store_that_never_answers_does_not_delay_the_status_section_of_the_replica()
    {
        await BootHangingAsync();

        var collected = await SectionOver(harness.Declarations).CollectAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        collected.Name.Should().Be(ReeveStatusSection.SectionName);
        harness.Resolver.InFlight.Should().Be(0, "collecting the status resolves nothing");
    }

    [Fact]
    public async Task A_secret_store_that_never_answers_leaves_the_rest_of_the_status_section_intact()
    {
        await BootHangingAsync();

        var values = await SectionOver(harness.Declarations).CollectValuesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        values.SafeMode.Should().BeTrue();
        values.SafeModeReason.Should().Be("3 consecutive boot failures");
        values.DeclaredSnapshots.Should().ContainSingle().Which.Sha.Should().BeNull("the references of the declaration were not checked");
    }

    [Fact]
    public async Task Collecting_the_status_does_not_start_a_check_of_the_references_on_every_tick()
    {
        await BootHangingAsync();
        var section = SectionOver(harness.Declarations);

        for (var tick = 0; tick < 3; tick++) await section.CollectValuesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        harness.Resolver.InFlight.Should().Be(0);
    }
}
