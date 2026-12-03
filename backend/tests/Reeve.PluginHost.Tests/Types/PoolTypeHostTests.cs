using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class PoolTypeHostTests
{
    private const string NoAssembly = "/nonexistent/plugin.dll";

    [Fact]
    public async Task Two_scopes_of_one_type_share_one_load_context_and_an_instance_has_its_own()
    {
        var typeContexts = new List<WeakReference>();
        var instanceContexts = 0;
        await using var rig = await PoolRig.StartAsync(
            contextCreated: _ => Interlocked.Increment(ref instanceContexts),
            typeContextCreated: context => typeContexts.Add(new WeakReference(context)));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first);
        await rig.OpenScopeAsync(second);

        var one = await rig.ProbeAsync(first);
        var two = await rig.ProbeAsync(second);
        await rig.CreateAsync(rig.CreateRequest(Guid.NewGuid()));
        var three = await rig.ProbeAsync(first);

        typeContexts.Should().HaveCount(1);
        instanceContexts.Should().Be(1);
        (one.Count, two.Count, three.Count).Should().Be((1, 2, 3));
        two.ObjectId.Should().Be(one.ObjectId);
    }

    [Fact]
    public async Task A_newer_assembly_gets_its_own_context_and_the_old_one_is_retired_when_its_last_scope_closes()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var old = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await rig.OpenScopeAsync(old, "sha-old");
        (await rig.ProbeAsync(old)).Count.Should().Be(1);

        await rig.OpenScopeAsync(newer, "sha-new");

        (await rig.ProbeAsync(old)).Count.Should().Be(2);
        (await rig.ProbeAsync(newer)).Count.Should().Be(1);
        rig.Types.ContextCount.Should().Be(2);
        await rig.CloseScopeAsync(old);

        rig.Types.ContextCount.Should().Be(1);
        CollectionOf(created[0]).Should().BeTrue("the context of the old assembly is retired once its last scope closed");
        (await rig.ProbeAsync(newer)).Count.Should().Be(2);
    }

    [Fact]
    public async Task A_context_is_not_retired_when_its_last_scope_closes_while_it_is_the_newest()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        await rig.OpenScopeAsync(first);
        (await rig.ProbeAsync(first)).Count.Should().Be(1);
        await rig.CloseScopeAsync(first);

        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(second);

        (await rig.ProbeAsync(second)).Count.Should().Be(2);
        rig.Types.ContextCount.Should().Be(1);
    }

    [Fact]
    public async Task Release_retires_a_type_once_its_scopes_are_closed()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var first = Guid.NewGuid();
        await rig.OpenScopeAsync(first);
        (await rig.ProbeAsync(first)).Count.Should().Be(1);

        await rig.ReleaseTypeAsync("POOL-fixture");

        rig.Types.ContextCount.Should().Be(1);
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(second);
        (await rig.ProbeAsync(second)).Count.Should().Be(1);
        (await rig.ProbeAsync(first)).Count.Should().Be(2);
        rig.Types.ContextCount.Should().Be(2);
        await rig.CloseScopeAsync(first);
        rig.Types.ContextCount.Should().Be(1);
        CollectionOf(created[0]).Should().BeTrue("the released context is retired once its last scope closed");
        await rig.CloseScopeAsync(second);
        await rig.ReleaseTypeAsync("pool-fixture");
        rig.Types.ContextCount.Should().Be(0);
        CollectionOf(created[1]).Should().BeTrue("a release retires a context that has no scope");
    }

    [Fact]
    public async Task A_call_for_a_closed_scope_is_refused_without_running_plugin_code()
    {
        await using var rig = await PoolRig.StartAsync();
        var closed = Guid.NewGuid();
        await rig.OpenScopeAsync(closed);
        (await rig.ProbeAsync(closed)).Count.Should().Be(1);
        await rig.CloseScopeAsync(closed);
        var next = Guid.NewGuid();
        await rig.OpenScopeAsync(next);

        var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(closed));

        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await rig.ProbeAsync(next)).Count.Should().Be(2);
    }

    [Fact]
    public async Task A_call_without_a_binding_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        await rig.OpenScopeAsync(Guid.NewGuid());

        var none = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(null));
        var unknown = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(Guid.NewGuid()));

        none.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        unknown.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task Closing_a_scope_waits_for_its_running_calls_then_refuses_its_host_calls()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var services = rig.Types.HostServicesOf(id)!;
        await services.AuditSink.WriteAsync("before", "type");
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        await Guarded.For(parking.Entered, "the parked call to start");

        var close = rig.CloseScopeAsync(id);
        await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

        close.IsCompleted.Should().BeFalse();
        var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(id));
        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        parking.Release();
        await Guarded.For(parked, "the parked call to end");
        await Guarded.For(close, "the close to answer");

        await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
        rig.Recorded<AuditRequest>().Should().ContainSingle(request => request.Action == "before");
        rig.Types.ScopeCount.Should().Be(0);
    }

    [Fact]
    public async Task A_close_stops_waiting_at_the_close_wait()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);
        var services = rig.Types.HostServicesOf(id)!;
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(id);
        try
        {
            await Guarded.For(parking.Entered, "the parked call to start");
            var close = rig.CloseScopeAsync(id);
            await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

            rig.HostTime.Advance(PoolDeadlines.ScopeCloseWait);
            await Guarded.For(close, "the close to answer after the close wait");

            await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
            rig.Types.ScopeCount.Should().Be(0);
        }
        finally
        {
            parking.Release();
        }

        await Guarded.For(parked.ContinueWith(_ => { }, TaskScheduler.Default), "the parked call to end");
    }

    [Fact]
    public async Task A_registration_is_activated_once_per_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-a");
        await rig.OpenScopeAsync(second, "sha-b");

        var again = await rig.ProbeAsync(first);
        var sameContext = await rig.ProbeAsync(first);
        var otherContext = await rig.ProbeAsync(second);

        sameContext.ObjectId.Should().Be(again.ObjectId);
        otherContext.ObjectId.Should().NotBe(again.ObjectId);
    }

    [Fact]
    public async Task A_registration_whose_constructor_throws_is_answered_factory_failed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.RefusingAsync(id));

        failure.Code.Should().Be(PluginCallCodes.FactoryFailed);
        failure.Message.Should().Contain("PluginForPool.PoolTypeRefusingRegistration").And.Contain("registration refused");
        (await rig.ProbeAsync(id)).Count.Should().Be(1);
    }

    [Fact]
    public async Task Opening_a_binding_twice_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(id, "sha-2"));

        failure.Code.Should().Be(PluginCallCodes.InstanceExists);
        rig.Types.ContextCount.Should().Be(1);
        rig.Types.ScopeCount.Should().Be(1);
    }

    [Fact]
    public async Task An_assembly_that_cannot_be_loaded_is_refused_and_leaves_no_context_behind()
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(Guid.NewGuid(), "sha-1", assemblyPath: NoAssembly));

        failure.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        rig.Types.ContextCount.Should().Be(0);
        rig.Types.ScopeCount.Should().Be(0);
    }

    [Fact]
    public async Task Closing_an_unknown_binding_answers_success()
    {
        await using var rig = await PoolRig.StartAsync();

        await rig.CloseScopeAsync(Guid.NewGuid());
        await rig.ReleaseTypeAsync("unknown-type");
    }

    [Fact]
    public async Task A_scope_opened_while_the_last_scope_of_a_superseded_context_is_closing_keeps_that_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var old = Guid.NewGuid();
        var newer = Guid.NewGuid();
        await rig.OpenScopeAsync(old, "sha-old");
        await rig.OpenScopeAsync(newer, "sha-new");
        (await rig.ProbeAsync(old)).Count.Should().Be(1);
        var parking = rig.TypeProbe.Parking = new PoolRig.Hold();
        var parked = rig.ParkAsync(old);
        await Guarded.For(parking.Entered, "the parked call to start");
        var close = rig.CloseScopeAsync(old);
        await Guarded.For(rig.HostTime.WhenTimerCreated(PoolDeadlines.ScopeCloseWait), "the close to wait for the running call");

        var reopened = Guid.NewGuid();
        await rig.OpenScopeAsync(reopened, "sha-old");
        parking.Release();
        await Guarded.For(parked, "the parked call to end");
        await Guarded.For(close, "the close to answer");

        (await rig.ProbeAsync(reopened)).Count.Should().Be(2);
        rig.Types.ContextCount.Should().Be(2);
        await rig.CloseScopeAsync(newer);
        rig.Types.ContextCount.Should().Be(1);
        (await rig.ProbeAsync(reopened)).Count.Should().Be(3);
        await rig.CloseScopeAsync(reopened);
        rig.Types.ContextCount.Should().Be(1);
        var last = Guid.NewGuid();
        await rig.OpenScopeAsync(last, "sha-old");
        (await rig.ProbeAsync(last)).Count.Should().Be(4);
    }

    [Fact]
    public async Task A_type_endpoint_set_finds_the_instances_of_the_session_it_was_registered_with()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        await rig.OpenScopeAsync(binding);

        (await rig.KnowsInstanceAsync(binding, instanceId)).Should().Be("False");
        await rig.CreateAsync(rig.CreateRequest(instanceId));

        (await rig.KnowsInstanceAsync(binding, instanceId)).Should().Be("True");
    }

    [Fact]
    public async Task The_type_s_factory_is_the_same_object_for_every_scope_of_a_context()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-a");
        await rig.OpenScopeAsync(second, "sha-a");
        await rig.OpenScopeAsync(other, "sha-b");

        var one = await rig.FactoryAsync(first);
        var again = await rig.FactoryAsync(first);
        var sibling = await rig.FactoryAsync(second);
        var otherContext = await rig.FactoryAsync(other);

        again.Should().Be(one);
        sibling.Should().Be(one);
        otherContext.Should().NotBe(one);
    }

    [Fact]
    public async Task A_type_whose_factory_cannot_be_found_is_answered_as_the_instance_path_answers_it()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.OpenScopeAsync(id, pluginTypeId: "no-such-type");

        var first = await Assert.ThrowsAsync<PoolCallException>(() => rig.FactoryAsync(id));
        var second = await Assert.ThrowsAsync<PoolCallException>(() => rig.FactoryAsync(id));

        first.Code.Should().Be(PluginCallCodes.TypeNotFound);
        second.Code.Should().Be(PluginCallCodes.TypeNotFound);
        first.Message.Should().Contain("no-such-type").And.Contain("pool-fixture");
    }

    [Fact]
    public async Task Session_end_closes_every_scope_and_retires_every_context()
    {
        var created = new List<WeakReference>();
        await using var rig = await PoolRig.StartAsync(typeContextCreated: context => created.Add(new WeakReference(context)));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.OpenScopeAsync(first, "sha-a");
        await rig.OpenScopeAsync(second, "sha-b");
        var services = rig.Types.HostServicesOf(first)!;

        await Guarded.For(rig.Types.CloseAllAsync(CancellationToken.None), "the pool to close every scope");

        rig.Types.ScopeCount.Should().Be(0);
        rig.Types.ContextCount.Should().Be(0);
        created.Should().HaveCount(2);
        created.Should().OnlyContain(context => CollectionOf(context));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => services.AuditSink.WriteAsync("after", "type"));
        var late = await Assert.ThrowsAsync<PoolCallException>(() => rig.ProbeAsync(second));
        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        await Assert.ThrowsAsync<PoolCallException>(() => rig.OpenScopeAsync(Guid.NewGuid()));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CollectionOf(WeakReference context)
    {
        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }
}
