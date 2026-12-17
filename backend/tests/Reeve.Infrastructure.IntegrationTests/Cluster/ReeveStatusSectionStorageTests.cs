using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Npgsql;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

public sealed class ReeveStatusSectionStorageTests(PlainPostgresFixture fixture) : IClassFixture<PlainPostgresFixture>
{
    [Fact]
    public async Task A_section_whose_fault_reason_and_safe_mode_reason_carry_a_nul_is_stored_as_jsonb_and_read_back()
    {
        var instance = Guid.NewGuid();
        var plugins = Substitute.For<IPluginFaultSnapshot>();
        plugins.StandingFaults().Returns([new StandingPluginFault(instance, "matter", "no\0module", null)]);
        plugins.WaitingForSecret().Returns([]);
        var safeMode = Substitute.For<ISafeModeState>();
        safeMode.IsActive.Returns(true);
        safeMode.Reason.Returns("boot\0loop");
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("reeve-0");
        var section = new ReeveStatusSection(new ReplicaProcessIdentity(replica), safeMode, plugins, new PluginStartupState(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(), new SecretProviderHealthSnapshot(),
            new SecretDiagnosticsSnapshot(), new HeldUnitKinds(),
            new Reeve.Infrastructure.Configuration.Managed.ManagedConfigurationReporter(TimeProvider.System),
            new Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotDeclarations([]),
            new Reeve.Infrastructure.Plugins.PoolAbsenceRule(new Reeve.Infrastructure.Plugins.PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])), new Reeve.Tests.Shared.FixedPoolAssignments(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), TimeProvider.System, Reeve.Tests.Shared.StartedHosts.StartedNow(TimeProvider.System)),
            new Reeve.Infrastructure.Plugins.Pools.LocalHostedPools(NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPlacements>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginInstanceManager>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginAssemblyChangeStore>()),
            new Reeve.Tests.Shared.FixedPoolClientFaults());

        var collected = await section.CollectAsync(CancellationToken.None);
        var payload = JsonSerializer.Serialize(collected.Values);
        await using var connection = new NpgsqlConnection(await fixture.CreateDatabaseAsync());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT $1::jsonb", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = payload, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        var stored = (string)(await command.ExecuteScalarAsync())!;

        var report = ReeveStatusValues.Parse(JsonElement.Parse(stored))!;
        report.SafeModeReason.Should().Be("boot�loop");
        report.FaultedPlugins.Should().ContainSingle().Which.Message.Should().Be("no�module");
    }
}
