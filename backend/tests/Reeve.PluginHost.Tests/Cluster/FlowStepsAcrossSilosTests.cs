using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Tests.Types;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed record SceneAsk(Guid InstanceId, string? HomeOfWatched);

public sealed class FlowStepSilos : IAsyncLifetime
{
    internal FlowStepSilo Scope { get; private set; } = null!;

    internal FlowStepSilo Instance { get; private set; } = null!;

    private readonly List<SceneAsk> scenesAsked = [];
    private Guid watched;

    public void Watch(Guid bindingId)
    {
        lock (scenesAsked)
        {
            watched = bindingId;
        }
    }

    internal IReadOnlyList<SceneAsk> ScenesAskedOf(Guid instanceId)
    {
        lock (scenesAsked)
        {
            return [.. scenesAsked.Where(ask => ask.InstanceId == instanceId)];
        }
    }

    public async ValueTask InitializeAsync() => (Scope, Instance) = await FlowStepSilo.StartPairAsync(RegisterSceneProbe);

    private void RegisterSceneProbe(PoolRig rig, BindingHomes homes) =>
        rig.Pair.A.Handle(
            SceneTargets.List,
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.SceneListResponse,
            (request, _, _) =>
            {
                lock (scenesAsked)
                {
                    scenesAsked.Add(new SceneAsk(request.InstanceId, homes.HomeOf(watched)));
                }

                return Task.FromResult(new SceneListResponse(JsonElement.Parse("[]")));
            });

    public async ValueTask DisposeAsync()
    {
        await Scope.DisposeAsync();
        await Instance.DisposeAsync();
    }
}

public sealed class FlowStepsAcrossSilosTests(FlowStepSilos silos) : IClassFixture<FlowStepSilos>
{
    private const string Fixture = "pool-fixture";
    private const string Created = "pool-fixture-repair";
    private const string HomeReplica = "replica-home";
    private const string Incarnation = "incarnation-1";

    [Fact]
    public async Task An_action_step_asked_on_the_scope_silo_runs_in_the_provider_of_the_instance_on_the_other_silo()
    {
        var instance = await CreatedOnInstanceSiloAsync(Fixture);
        var binding = await OpenedOnScopeSiloAsync(Fixture, instance);

        var answer = await Guarded.For(
            FlowCalls.ActionSubmitAsync(silos.Scope.Rig, binding, instance, "pair", "context", context: FlowCalls.ActionContext("action-4")),
            "the action step");

        answer.Message.Should().Be($"action-4|{FlowCalls.UserId}|{instance}|pair");
        silos.Scope.Rig.Host.InstanceIds.Should().NotContain(instance);
        silos.Instance.Rig.Host.InstanceIds.Should().Contain(instance);
    }

    [Fact]
    public async Task An_action_step_on_the_instance_silo_carries_the_grant_of_the_scope_and_lends_its_home_only_for_the_step()
    {
        var instance = await CreatedOnInstanceSiloAsync(Fixture);
        var granted = await OpenedOnScopeSiloAsync(Fixture, instance, ["scenes"]);
        var denied = await OpenedOnScopeSiloAsync(Fixture, instance);
        var answers = FlowCalls.Answers(("facade", "scenes.list"));
        silos.Watch(granted);

        var allowed = await Guarded.For(FlowCalls.ActionSubmitAsync(silos.Scope.Rig, granted, instance, "pair", "facade", answers), "the granted step");
        var refused = await Guarded.For(FlowCalls.ActionSubmitAsync(silos.Scope.Rig, denied, instance, "pair", "facade", answers), "the denied step");

        allowed.Message.Should().Be("facade-result:[]");
        refused.Message.Should().StartWith("facade-error:");
        silos.ScenesAskedOf(instance).Should().Equal(new SceneAsk(instance, HomeReplica));

        silos.Instance.Homes.HomeKeyOf(granted).Should().BeNull();
        silos.Instance.Homes.HomeKeyOf(denied).Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_of_the_instance_s_provider_reaches_the_scope_silo_with_its_code()
    {
        var instance = await CreatedOnInstanceSiloAsync(Fixture);
        var binding = await OpenedOnScopeSiloAsync(Fixture, instance);

        var unknown = () => FlowCalls.ActionSubmitAsync(silos.Scope.Rig, binding, instance, "other", "finish");

        (await unknown.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.FlowUnknown);
    }

    [Fact]
    public async Task A_repair_flow_is_started_and_submitted_in_the_provider_of_the_instance_on_the_other_silo()
    {
        var instance = await CreatedOnInstanceSiloAsync(Created, ("repair-value", "alpha"));
        var binding = await OpenedOnScopeSiloAsync(Created, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(silos.Scope.Rig, binding, "created-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(silos.Scope.Rig, binding, "created-repair", "any", context: FlowCalls.RepairContext(instance)),
            "the repair submit");

        start.Step!.Title.Should().Be("alpha");
        submit.Message.Should().StartWith("alpha:");
        silos.Instance.Homes.HomeKeyOf(binding).Should().BeNull();
    }

    [Fact]
    public async Task A_repair_flow_of_an_instance_that_runs_on_no_silo_is_read_from_the_type_on_the_scope_silo()
    {
        var instance = Guid.NewGuid();
        var binding = await OpenedOnScopeSiloAsync(Created, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(silos.Scope.Rig, binding, "type-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(silos.Scope.Rig, binding, "type-repair", "any", context: FlowCalls.RepairContext(instance)),
            "the repair submit");

        start.Step!.Id.Should().Be("type-start");
        submit.Message.Should().Be("type");
    }

    private async Task<Guid> CreatedOnInstanceSiloAsync(string pluginTypeId, params (string Key, string Value)[] config)
    {
        var rig = silos.Instance.Rig;
        var instance = Guid.NewGuid();
        var request = rig.CreateRequest(instance, null, config);
        await Guarded.For(rig.CreateAsync(request with { Grant = request.Grant with { PluginTypeId = pluginTypeId } }), "the create");
        await Guarded.For(rig.StartInstanceAsync(instance), "the start");
        return instance;
    }

    private async Task<Guid> OpenedOnScopeSiloAsync(string pluginTypeId, Guid subjectId, IReadOnlyList<string>? facades = null)
    {
        var binding = Guid.NewGuid();
        await Guarded.For(silos.Scope.Rig.OpenScopeAsync(binding, pluginTypeId: pluginTypeId, subjectId: subjectId, facades: facades), "the scope opening");
        silos.Scope.Homes.Remember(binding, HomeReplica, Incarnation);
        return binding;
    }
}
