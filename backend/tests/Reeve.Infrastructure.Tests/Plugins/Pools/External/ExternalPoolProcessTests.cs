using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Loading;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class ExternalPoolProcessTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string External = "garage";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FixedPoolAssignments assignments = new();
    private readonly TestHostApplicationLifetime lifetime = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private readonly List<PooledScope> opened = [];
    private PoolHostContainer container = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions
        {
            PluginsDirectory = _root,
            Lifetime = lifetime,
            Replace = services =>
            {
                services.RemoveAll<IPoolAssignments>();
                services.AddSingleton<IPoolAssignments>(assignments);
            },
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var scope in opened)
            {
                await scope.DisposeAsync().AsTask().WaitAsync(HangGuard);
            }

            await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
        }
        finally
        {
            await container.DisposeAsync();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_real_pool_host_connects_and_its_pool_is_published_beside_the_default_pool()
    {
        var defaultReplica = await container.ReplicaAsync();

        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);

        external.PoolId.Should().Be(External);
        external.ProcessId.Should().Be(process.ProcessId);
        external.ReplicaId.Should().NotBe(defaultReplica.ReplicaId);
        container.PoolDirectory.TryGetLocal(PoolIds.Default).Should().BeSameAs(defaultReplica);
        container.PoolDirectory.TryGetLocal(External).Should().BeSameAs(external);
        container.PoolDirectory.Published.Select(replica => replica.PoolId).Should().BeEquivalentTo([PoolIds.Default, External]);
    }

    [Fact]
    public async Task An_instance_of_a_type_assigned_to_the_external_pool_starts_there_and_answers_its_health()
    {
        var defaultReplica = await container.ReplicaAsync();
        assignments.Assign(FixtureTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {process.ProcessId}");

        PoolOfRunning().Should().Be(External);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
        container.Bindings.InstancesBoundTo(external.ReplicaId).Should().Equal(_instanceId);
        container.Bindings.InstancesBoundTo(defaultReplica.ReplicaId).Should().BeEmpty();
        probe.Lines().Should().NotContain($"started {defaultReplica.ProcessId}");
    }

    [Fact]
    public async Task A_type_moves_from_the_default_pool_to_the_external_pool_and_back()
    {
        var defaultReplica = await container.ReplicaAsync();
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {defaultReplica.ProcessId}");
        var scopeInDefault = await OpenScopeAsync();

        assignments.Assign(FixtureTypeId, External);
        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);
        await probe.WaitForLineAsync($"started {process.ProcessId}");
        var scopeInExternal = await OpenScopeAsync();

        PoolOfRunning().Should().Be(External);
        container.Bindings.InstancesBoundTo(external.ReplicaId).Should().Equal(_instanceId);
        container.Bindings.InstancesBoundTo(defaultReplica.ReplicaId).Should().BeEmpty();
        scopeInDefault.ReplicaId.Should().Be(defaultReplica.ReplicaId);
        scopeInDefault.Ended.IsCancellationRequested.Should().BeTrue();
        scopeInExternal.ReplicaId.Should().Be(external.ReplicaId);
        scopeInExternal.Ended.IsCancellationRequested.Should().BeFalse();

        assignments.Assign(FixtureTypeId, PoolIds.Default);
        await Convergence().RunAsync(CancellationToken.None).WaitAsync(HangGuard);
        var scopeBack = await OpenScopeAsync();

        PoolOfRunning().Should().Be(PoolIds.Default);
        container.Bindings.InstancesBoundTo(defaultReplica.ReplicaId).Should().Equal(_instanceId);
        container.Bindings.InstancesBoundTo(external.ReplicaId).Should().BeEmpty();
        scopeInExternal.Ended.IsCancellationRequested.Should().BeTrue();
        scopeBack.ReplicaId.Should().Be(defaultReplica.ReplicaId);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task When_the_external_pool_s_process_is_killed_its_pool_is_unpublished_and_its_instance_reads_the_pool_cause()
    {
        assignments.Assign(FixtureTypeId, External);
        var process = await container.StartExternalPoolAsync(External);
        var external = await container.ExternalReplicaAsync(External);
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {process.ProcessId}");
        var unpublished = container.Logs.WhenLoggedAsync((_, message) =>
            message.Contains($"Pool {External} replica {external.ReplicaId.Value}", StringComparison.Ordinal)
            && message.Contains("is not connected", StringComparison.Ordinal));

        using (var child = System.Diagnostics.Process.GetProcessById(process.ProcessId))
        {
            child.Kill();
        }

        await unpublished.WaitAsync(HangGuard);
        var health = manager.GetHealth(_instanceId);

        container.PoolDirectory.TryGetLocal(External).Should().BeNull();
        container.PoolDirectory.Of(External).Should().Match<PoolPresence>(presence => presence.Replica == null && presence.EverPublished);
        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Contain($"'{External}'").And.Contain("not connected");
    }

    [Fact]
    public async Task A_fresh_process_is_refused_while_the_first_one_s_slot_is_held()
    {
        var first = await container.StartExternalPoolAsync(External);
        var published = await container.ExternalReplicaAsync(External);

        var second = await container.StartExternalPoolAsync(External);
        await second.WaitForErrorAsync("pool_already_connected");

        container.HoldsNoExternalToken(second.ErrorText).Should().BeTrue("the refused process writes no token");
        second.HasExited.Should().BeFalse("a refused pool keeps retrying");
        await second.DisposeAsync();
        container.PoolDirectory.TryGetLocal(External).Should().BeSameAs(published);
        first.HasExited.Should().BeFalse();
    }

    [Fact]
    public async Task When_the_container_s_host_begins_to_stop_the_external_pool_s_process_exits_with_zero()
    {
        var process = await container.StartExternalPoolAsync(External);
        await container.ExternalReplicaAsync(External);

        await lifetime.SignalStoppingAsync();

        (await process.ExitCodeAsync()).Should().Be(0);
    }

    private PluginPoolAssignmentConvergence Convergence()
    {
        _records.MarkBootFinished();
        return new(
            container.Services.GetRequiredService<IMisplacedScopes>(), manager, _records, new SafeModeState(false, null),
            Options.Create(new PluginsOptions()), TimeProvider.System, NullLogger<PluginPoolAssignmentConvergence>.Instance, _lifetime);
    }

    private string? PoolOfRunning() => ((PooledPlugin)manager.GetLoadedPlugin(_instanceId)!).PoolId;

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private async Task<PooledScope> OpenScopeAsync()
    {
        var assemblyPath = PoolFixtureAssemblies.PathOf("PluginForPool");
        var declared = PluginDeclarations.Of(new PluginTypeDescriber().Describe(assemblyPath, FixtureTypeId));
        var scope = await container.Services.GetRequiredService<IPooledScopes>().OpenAsync(
            PooledFactories.ScopeRequest(FixtureTypeId, assemblyPath, Guid.NewGuid(), PoolHostFakes.Create().Host, declaration: declared),
            CancellationToken.None).WaitAsync(HangGuard);
        opened.Add(scope);
        return scope;
    }
}
