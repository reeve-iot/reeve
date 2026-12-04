using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class TriggerHostEndpointsTests
{
    private static readonly TimeSpan Guard = PooledTriggerRig.Guard;

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public async Task A_fire_reaches_the_runner_s_context_with_its_key_and_payload()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        var plugin = rig.NewPlugin(triggerId);
        await plugin.StartAsync(rig.NewContext(), CancellationToken.None).WaitAsync(Guard);
        var bindingId = rig.Scopes.Opened.Single().BindingId;

        await rig.FireAsync(
            bindingId,
            triggerId,
            "key-1",
            new Dictionary<string, JsonElement>
            {
                ["whole"] = Element(7L),
                ["fraction"] = Element(2.5),
                ["text"] = Element("hello"),
                ["flag"] = Element(true),
                ["nothing"] = JsonSerializer.SerializeToElement<object?>(null),
            });

        var fire = rig.Fires.Should().ContainSingle().Subject;
        fire.Key.Should().Be("key-1");
        fire.Payload.Should().NotBeNull();
        fire.Payload!["whole"].Should().BeOfType<long>().Which.Should().Be(7L);
        fire.Payload["fraction"].Should().BeOfType<double>().Which.Should().Be(2.5);
        fire.Payload["text"].Should().Be("hello");
        fire.Payload["flag"].Should().Be(true);
        fire.Payload.Should().ContainKey("nothing").WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task A_fire_without_a_key_or_a_payload_reaches_the_context_as_nulls()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        var plugin = rig.NewPlugin(triggerId);
        await plugin.StartAsync(rig.NewContext(), CancellationToken.None).WaitAsync(Guard);

        await rig.FireAsync(rig.Scopes.Opened.Single().BindingId, triggerId, null, null);

        var fire = rig.Fires.Should().ContainSingle().Subject;
        fire.Key.Should().BeNull();
        fire.Payload.Should().BeNull();
    }

    [Fact]
    public async Task A_fire_of_a_binding_that_is_not_an_arm_is_refused()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var subject = Guid.NewGuid();
        var scope = await rig.Scopes.OpenAsync(rig.Scopes.RequestFor(subjectId: subject));

        var call = () => rig.FireAsync(scope.BindingId, subject, null, null);

        var refusal = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        refusal.Message.Should().Contain("The binding is not an armed trigger");
        rig.Fires.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fire_of_an_instance_binding_is_refused()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var subject = Guid.NewGuid();
        var binding = new PooledBinding(PooledBindingKind.Instance, ScopeRig.TypeId, subject, rig.Scopes.Replica.ReplicaId, PoolHostFakes.Create().Host);
        rig.Scopes.Bindings.Bind(binding);
        rig.Scopes.Arms.Add(binding, rig.NewContext());
        try
        {
            var call = () => rig.FireAsync(binding.BindingId, subject, null, null);

            (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
            rig.Fires.Should().BeEmpty();
        }
        finally
        {
            rig.Scopes.Arms.Remove(binding);
            rig.Scopes.Bindings.Unbind(binding);
        }
    }

    [Fact]
    public async Task A_fire_whose_subject_is_not_the_binding_s_is_refused()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        var plugin = rig.NewPlugin(triggerId);
        await plugin.StartAsync(rig.NewContext(), CancellationToken.None).WaitAsync(Guard);

        var call = () => rig.FireAsync(rig.Scopes.Opened.Single().BindingId, Guid.NewGuid(), null, null);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Fires.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fire_key_over_the_text_bound_is_refused()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        var plugin = rig.NewPlugin(triggerId);
        await plugin.StartAsync(rig.NewContext(), CancellationToken.None).WaitAsync(Guard);
        var key = new string('k', PoolCallLimits.MaxErrorMessageLength + 1);

        var call = () => rig.FireAsync(rig.Scopes.Opened.Single().BindingId, triggerId, key, null);

        var refusal = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(PoolCallCodes.MalformedRequest);
        refusal.Message.Should().NotContain(key);
        rig.Fires.Should().BeEmpty();

        await rig.FireAsync(rig.Scopes.Opened.Single().BindingId, triggerId, new string('k', PoolCallLimits.MaxErrorMessageLength), null);
        rig.Fires.Should().ContainSingle();
    }
}
