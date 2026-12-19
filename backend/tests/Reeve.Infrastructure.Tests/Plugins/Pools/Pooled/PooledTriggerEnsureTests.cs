using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledTriggerEnsureTests
{
    private const string TypeId = "scope.fixture";

    private readonly PooledBindings bindings = new();
    private readonly FixedPoolAssignments assignments = new();
    private readonly ProbedScopes scopes;

    public PooledTriggerEnsureTests()
    {
        scopes = new ProbedScopes(bindings);
        assignments.Assign(TypeId, ProbedScopes.DefaultPoolId);
    }

    private async Task<ILosableTrigger> StartedAsync()
    {
        var owner = new PooledPartsOwner(TypeId, "fixture.dll", "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        var services = new PooledTriggerServices(scopes, bindings, assignments, new PooledTriggerArms(), NullLoggerFactory.Instance, new PoolFailures());
        var plugin = new PooledTriggerPlugin(owner, "fixture.trigger", PooledTriggerRig.Config(Guid.NewGuid()), services);
        await plugin.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);
        return plugin;
    }

    [Fact]
    public async Task A_trigger_whose_scope_answers_open_is_not_lost()
    {
        var trigger = await StartedAsync();

        (await trigger.IsLostAsync(CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_trigger_whose_scope_activation_came_back_empty_is_lost()
    {
        var trigger = await StartedAsync();
        scopes.Latest.Open = false;

        (await trigger.IsLostAsync(CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_trigger_whose_scope_cannot_be_asked_is_lost()
    {
        var trigger = await StartedAsync();
        scopes.Latest.Answers = false;

        (await trigger.IsLostAsync(CancellationToken.None)).Should().BeTrue("no answer from the pool counts as not running");
    }

    [Fact]
    public async Task A_trigger_whose_type_moved_to_another_pool_is_lost_although_its_old_scope_is_still_open()
    {
        var trigger = await StartedAsync();
        assignments.Assign(TypeId, "another-pool");

        (await trigger.IsLostAsync(CancellationToken.None)).Should().BeTrue();
        scopes.Latest.Open.Should().BeTrue();
    }

    [Fact]
    public async Task A_trigger_the_runner_disposed_is_never_lost()
    {
        var trigger = await StartedAsync();
        scopes.Latest.Open = false;
        await ((ITriggerPlugin)trigger).DisposeAsync();

        (await trigger.IsLostAsync(CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_trigger_arms_its_own_scope_with_the_trigger_kind_of_scope()
    {
        _ = await StartedAsync();

        scopes.Latest.Calls.Select(call => call.Target).Should().Equal(TriggerTargets.Arm);
    }
}
