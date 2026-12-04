using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledDrainReloadTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";

    private PooledRig rig = null!;
    private PluginInstanceManager? manager;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        HostServicesAre(PoolHostFakes.Create().Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None).GuardedAsync("the manager to stop");
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task A_reload_of_a_pooled_instance_carries_its_state_to_the_new_copy_and_audits_success()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path), ("drain", "state"));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the start"));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the reload");

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        probe.Lines().Should().ContainInOrder("drain-capture", "stopped", "disposed", "creating", "drain-restore:3:010203");
        rig.Calls.CountOf(DrainTargetCapture).Should().Be(1);
        rig.Calls.CountOf(DrainTargetRestore).Should().Be(1);
        var entry = DrainAudits("plugin.drain.succeeded").Should().ContainSingle().Which;
        JsonSerializer.Serialize(entry.Metadata).Should().Contain("\"bytes\":3");
        DrainAudits("plugin.drain.failed").Should().BeEmpty();
        Occurrences(FixtureTypeId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_state_the_frame_refuses_reloads_without_state_and_audits_the_failure()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path), ("drain", "huge"));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the start"));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the reload");

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Calls.CountOf(DrainTargetRestore).Should().Be(0);
        probe.Lines().Should().NotContain(line => line.StartsWith("drain-restore", StringComparison.Ordinal));
        var entry = DrainAudits("plugin.drain.failed").Should().ContainSingle().Which;
        JsonSerializer.Serialize(entry.Metadata).Should().Contain("\"reason\":\"exception\"").And.Contain("\"exceptionType\":\"PooledPluginCallException\"");
        DrainAudits("plugin.drain.succeeded").Should().BeEmpty();
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().Contain("drain capture threw").And.Contain("frame");
    }

    [Fact]
    public async Task A_restore_the_pool_fails_is_audited_and_the_instance_runs()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path), ("drain", "state"), ("drain-restore", "throw"));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the start"));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the reload");

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        probe.Lines().Should().Contain("drain-restore:3:010203");
        var entry = DrainAudits("plugin.drain.failed").Should().ContainSingle().Which;
        JsonSerializer.Serialize(entry.Metadata).Should().Contain("\"reason\":\"restore_exception\"").And.Contain("\"exceptionType\":\"PooledPluginCallException\"");
        DrainAudits("plugin.drain.succeeded").Should().BeEmpty();
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().Contain("restoring the drained state failed").And.Contain("drain restore refused");
    }

    private const string DrainTargetCapture = "plugin.drain.capture";
    private const string DrainTargetRestore = "plugin.drain.restore";

    private List<AuditEntry> DrainAudits(string action) =>
        _audit.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Select(call => (AuditEntry)call.GetArguments()[0]!)
            .Where(entry => entry.Action == action)
            .ToList();

    private PluginInstanceManager ManagerListing()
    {
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(), rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Bindings, rig.Time,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new PluginsOptions()), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));
        return NewManager(pooledTypes: types);
    }
}
