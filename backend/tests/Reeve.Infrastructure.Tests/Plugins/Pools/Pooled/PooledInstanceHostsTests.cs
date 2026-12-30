using System.Collections.Frozen;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInstanceHostsTests
{
    private const string TypeId = "fixture.plugin";
    private const string Probe = "host.test-probe";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private static readonly PluginTypeEntry Installed = new(TypeId, Guid.NewGuid(), "1.0.0", "sha", SignatureStatus.Verified);

    private readonly Guid instance = Guid.NewGuid();
    private readonly FakeTimeProvider clock = new();
    private readonly ScriptedInstanceFacts facts = new();
    private readonly ScriptedInstanceAssembly assembly = new();
    private readonly PooledBindings bindings = new();
    private readonly PoolHostObservers observers;
    private readonly PooledInstanceHosts hosts;
    private readonly List<PooledBinding> served = [];

    public PooledInstanceHostsTests()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-a");
        hosts = new PooledInstanceHosts(facts, assembly, bindings, replica, clock, NullLogger<PooledInstanceHosts>.Instance);
        observers = new PoolHostObservers(
            () => [new ProbeEndpoints(new HostEndpoints(bindings, hosts, replicaId => observers!.PoolOf(replicaId), NullLogger<HostEndpoints>.Instance), served)],
            "replica-a",
            TimeProvider.System,
            NullLoggerFactory.Instance);
        facts.Publish(Facts());
    }

    private static InstanceRowFacts Facts(string? poolId = "pool-a") => new(TypeId, true, 1, Installed, poolId, PluginGrantTypeState.None);

    private Task<CallResult> CallAsync(string poolId, string target = Probe, Guid? binding = null) =>
        observers.For(poolId).HostCall(new HostCall(
            binding, target, JsonSerializer.SerializeToUtf8Bytes(new InstanceRef(instance), PoolPluginJson.Default.InstanceRef), null, null));

    private static string? CodeOf(CallResult result) => (result as CallResult.Failed)?.Fault.Code;

    private async Task<string?> RefusalOf(string? askingPoolId)
    {
        try
        {
            await hosts.GetAsync(instance, askingPoolId, CancellationToken.None);
            return null;
        }
        catch (PoolCallException exception)
        {
            return exception.Code;
        }
    }

    [Fact]
    public async Task A_replica_that_never_started_the_instance_serves_its_calls_from_one_host()
    {
        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Ok>();
        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Ok>();

        served.Should().HaveCount(2);
        served[1].Should().BeSameAs(served[0]);
        served[0].SubjectId.Should().Be(instance);
        assembly.Built.Should().ContainSingle();
        assembly.Ingestion.Should().Equal("active");
        facts.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_call_of_one_pool_for_an_instance_of_another_pool_is_refused_and_leaves_the_host_of_the_rightful_pool_alone()
    {
        await CallAsync("pool-a");

        CodeOf(await CallAsync("pool-b")).Should().Be(PluginCallCodes.InstanceUnknown);

        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Ok>();
        assembly.Built.Should().ContainSingle();
        served.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_call_over_an_observer_of_no_pool_is_refused_and_not_taken_for_a_call_of_the_backend()
    {
        var stray = PoolReplicaId.New();
        using var observer = new PoolHostObserver(
            stray,
            [new ProbeEndpoints(new HostEndpoints(bindings, hosts, observers.PoolOf, NullLogger<HostEndpoints>.Instance), served)],
            TimeProvider.System,
            NullLogger.Instance);

        var result = await observer.HostCall(new HostCall(
            null, Probe, JsonSerializer.SerializeToUtf8Bytes(new InstanceRef(instance), PoolPluginJson.Default.InstanceRef), null, null));

        CodeOf(result).Should().Be(PluginCallCodes.InstanceUnknown);
        served.Should().BeEmpty();
        assembly.Built.Should().BeEmpty();
    }

    [Fact]
    public async Task A_target_that_serves_only_type_scopes_refuses_a_call_that_names_no_binding()
    {
        CodeOf(await CallAsync("pool-a", Probe + ".types")).Should().Be(PluginCallCodes.InstanceUnknown);

        assembly.Built.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_that_names_a_binding_that_is_gone_is_refused_and_gets_no_host_of_the_instance()
    {
        CodeOf(await CallAsync("pool-a", binding: Guid.NewGuid())).Should().Be(PluginCallCodes.InstanceUnknown);

        served.Should().BeEmpty();
        assembly.Built.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disabled_instance_is_refused_and_its_host_ends()
    {
        var host = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);

        facts.Publish(Facts() with { IsEnabled = false });

        host.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        await assembly.Built[0].Disposed.WaitAsync(Guard);
        assembly.Ingestion.Should().Equal("active", "retired");
        (await RefusalOf("pool-a")).Should().Be(PluginCallCodes.InstanceUnknown);
        (await RefusalOf(null)).Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_deleted_instance_is_refused_and_its_host_ends()
    {
        var host = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);

        facts.Publish(null);

        host.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        (await RefusalOf("pool-a")).Should().Be(PluginCallCodes.InstanceUnknown);
        (await RefusalOf(null)).Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task An_instance_of_a_type_without_an_installation_is_served()
    {
        facts.Publish(Facts() with { Type = null });

        (await RefusalOf("pool-a")).Should().BeNull();
    }

    [Fact]
    public async Task After_a_move_only_the_new_pool_is_served_and_the_host_of_the_old_pool_ends()
    {
        var before = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);

        facts.Publish(Facts("pool-b"));

        before.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        CodeOf(await CallAsync("pool-a")).Should().Be(PluginCallCodes.InstanceUnknown);
        (await CallAsync("pool-b")).Should().BeOfType<CallResult.Ok>();
        served.Should().ContainSingle().Which.ReplicaId.Should().Be(PoolHostObservers.IdOf("replica-a", "pool-b"));
    }

    [Fact]
    public async Task The_backend_itself_is_served_whatever_the_pool_is_but_not_without_a_pool()
    {
        var pool = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);
        var backend = await hosts.GetAsync(instance, null, CancellationToken.None);
        facts.Publish(Facts(poolId: null));

        backend.Should().BeSameAs(pool);
        backend.DeviceEvents.Should().BeSameAs(assembly.Built[0].Sink);
        (await RefusalOf(null)).Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_refusal_from_stale_memory_is_corrected_by_the_row()
    {
        facts.Memory = null;

        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Ok>();
        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Ok>();

        facts.Reads.Should().Be(1);
        assembly.Built.Should().ContainSingle();
    }

    [Fact]
    public async Task A_refused_instance_is_read_from_the_database_at_most_once_in_five_seconds_per_pool()
    {
        facts.Publish(Facts() with { IsEnabled = false });
        await RefusalOf("pool-a");
        await RefusalOf("pool-b");
        clock.Advance(PooledInstanceHosts.RereadInterval - TimeSpan.FromMilliseconds(1));
        await RefusalOf("pool-a");
        var within = facts.Reads;
        facts.Rows = Facts();
        clock.Advance(TimeSpan.FromMilliseconds(1));

        var after = await RefusalOf("pool-a");

        within.Should().Be(2);
        after.Should().BeNull();
        facts.Reads.Should().Be(3);
    }

    [Fact]
    public async Task A_row_that_was_read_does_not_overrule_memory_that_moved_since()
    {
        facts.Memory = null;
        (await RefusalOf("pool-a")).Should().BeNull();

        facts.Publish(Facts() with { IsEnabled = false });

        (await RefusalOf("pool-a")).Should().Be(PluginCallCodes.InstanceUnknown);
        facts.Reads.Should().Be(2);
    }

    [Fact]
    public async Task A_row_read_for_one_pool_does_not_refuse_the_pool_the_type_moved_to_while_memory_is_behind()
    {
        facts.Memory = null;
        (await RefusalOf("pool-a")).Should().BeNull();
        facts.Memory = Facts();
        facts.Rows = Facts("pool-b");

        (await RefusalOf("pool-b")).Should().BeNull();
    }

    [Fact]
    public async Task The_pool_the_type_moved_to_is_admitted_from_the_rows_while_memory_still_has_no_row()
    {
        facts.Memory = null;
        (await RefusalOf("pool-a")).Should().BeNull();
        facts.Rows = Facts("pool-b");

        (await RefusalOf("pool-b")).Should().BeNull();
    }

    [Fact]
    public async Task An_instance_disabled_and_enabled_again_is_admitted_from_the_rows_while_memory_is_behind()
    {
        facts.Memory = null;
        (await RefusalOf("pool-a")).Should().BeNull();
        facts.Publish(Facts() with { IsEnabled = false });
        facts.Rows = Facts();

        (await RefusalOf("pool-a")).Should().BeNull();
    }

    [Fact]
    public async Task A_pool_that_lagging_memory_still_names_does_not_take_the_instance_back_from_the_pool_the_rows_name()
    {
        facts.Rows = Facts("pool-b");
        var host = await hosts.GetAsync(instance, "pool-b", CancellationToken.None);

        var refused = await RefusalOf("pool-a");
        var after = await hosts.GetAsync(instance, "pool-b", CancellationToken.None);

        refused.Should().Be(PluginCallCodes.InstanceUnknown);
        after.Should().BeSameAs(host);
        host.Binding.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_the_backend_built_from_the_rows_survives_a_change_that_does_not_concern_it_while_memory_is_behind()
    {
        facts.Memory = null;
        var host = await hosts.GetAsync(instance, null, CancellationToken.None);

        facts.Announce();

        host.Binding.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_the_database_cannot_confirm_serves_nothing()
    {
        facts.Memory = null;
        facts.Outage = new TimeoutException("no database");

        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Failed>();
        (await CallAsync("pool-a")).Should().BeOfType<CallResult.Failed>();

        served.Should().BeEmpty();
        facts.Reads.Should().Be(1);
    }

    public static TheoryData<string> Changes => ["revision", "grant", "type"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_changed_configuration_grant_or_type_entry_builds_a_new_host_and_ends_the_old_one(string change)
    {
        var before = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);
        var repository = Guid.NewGuid();

        facts.Publish(change switch
        {
            "revision" => Facts() with { ConfigRevision = 2 },
            "grant" => Facts() with
            {
                Grant = new PluginGrantTypeState(new Dictionary<Guid, PluginGrantRow> { [repository] = new(repository, ["devices.read"], [], []) }.ToFrozenDictionary()),
            },
            _ => Facts() with { Type = Installed with { InstalledVersion = "1.1.0" } },
        });
        var after = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);

        after.Should().NotBeSameAs(before);
        before.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        await assembly.Built[0].Disposed.WaitAsync(Guard);
        after.Binding.Ended.IsCancellationRequested.Should().BeFalse();
        assembly.Built[1].Facts.Should().Be(facts.Memory);
    }

    [Fact]
    public async Task Calls_that_arrive_together_wait_for_one_build()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        assembly.BeforeBuilt = () => release.Task;
        var calls = Enumerable.Range(0, 8).Select(_ => hosts.GetAsync(instance, "pool-a", CancellationToken.None).AsTask()).ToList();

        release.SetResult();
        var got = await Task.WhenAll(calls).WaitAsync(Guard);

        got.Distinct().Should().ContainSingle();
        assembly.Built.Should().ContainSingle();
    }

    [Fact]
    public async Task An_instance_disabled_while_its_host_is_built_is_not_served()
    {
        assembly.BeforeBuilt = () =>
        {
            facts.Publish(Facts() with { IsEnabled = false });
            return Task.CompletedTask;
        };

        (await RefusalOf("pool-a")).Should().Be(PluginCallCodes.InstanceUnknown);

        await assembly.Built.Should().ContainSingle().Subject.Disposed.WaitAsync(Guard);
    }

    private Task<CreateInstanceRequest> StartAsync(Action? whileIssued = null) =>
        hosts.StartAsync(instance, "pool-a", null!, assembled =>
        {
            var binding = new PooledBinding(PooledBindingKind.Instance, TypeId, instance, observers.For("pool-a").ReplicaId, assembled.Services);
            bindings.Bind(binding);
            whileIssued?.Invoke();
            return Task.FromResult(new AssembledSpec(binding, new CreateInstanceRequest(instance, binding.BindingId, new Dictionary<string, string>(), null!)));
        }, CancellationToken.None);

    [Fact]
    public async Task A_start_replaces_the_host_and_its_calls_are_served_with_and_without_the_binding_of_the_spec()
    {
        var before = await hosts.GetAsync(instance, "pool-a", CancellationToken.None);

        var create = await StartAsync();
        var named = await CallAsync("pool-a", binding: create.BindingId);
        var unnamed = await CallAsync("pool-a");

        before.Binding.Ended.IsCancellationRequested.Should().BeTrue();
        named.Should().BeOfType<CallResult.Ok>();
        unnamed.Should().BeOfType<CallResult.Ok>();
        served.Select(binding => binding.BindingId).Should().Equal(create.BindingId, create.BindingId);
        assembly.Built.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_start_during_which_the_configuration_changes_is_retried_and_leaves_no_binding()
    {
        var start = () => StartAsync(() => facts.Publish(Facts() with { ConfigRevision = 2 }));

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(InstanceFaults.SpecUnavailable);

        await assembly.Built.Should().ContainSingle().Subject.Disposed.WaitAsync(Guard);
    }

    private sealed class ProbeEndpoints(HostEndpoints endpoints, List<PooledBinding> served) : IPoolHostEndpoints
    {
        public void Register(IPoolHandlers handlers, PoolReplicaId replica)
        {
            foreach (var (target, kinds) in new[] { (Probe, BindingKinds.Instance), (Probe + ".types", BindingKinds.Type) })
            {
                endpoints.Handle(handlers, replica, target, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, (binding, _, _) =>
                {
                    served.Add(binding);
                    return Task.FromResult(new PoolEmpty());
                }, kinds);
            }
        }
    }
}
