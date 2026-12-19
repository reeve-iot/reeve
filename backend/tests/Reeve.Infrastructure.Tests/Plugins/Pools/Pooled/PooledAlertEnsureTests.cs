using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledAlertEnsureTests : IAsyncLifetime
{
    private const string TypeId = "scope.fixture";
    private const string Subscriber = "Fixture.Alerts.FixtureSubscriber";

    private readonly PooledBindings bindings = new();
    private readonly FixedPoolAssignments assignments = new();
    private readonly FakeTimeProvider time = new();
    private readonly Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster roster = NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>();
    private readonly Reeve.Infrastructure.Plugins.Pools.Envelope.IPoolObserverRegistrations registrations = NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Envelope.IPoolObserverRegistrations>();
    private readonly ProbedScopes scopes;
    private readonly PooledAlertSubscriber subscriber;

    public PooledAlertEnsureTests()
    {
        scopes = new ProbedScopes(bindings);
        assignments.Assign(TypeId, ProbedScopes.DefaultPoolId);
        var owner = new PooledPartsOwner(TypeId, "fixture.dll", "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        subscriber = new PooledAlertSubscriber(owner, Subscriber, PoolHostFakes.Create().Host, scopes, assignments, () => roster, () => registrations, time, NullLogger.Instance);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await subscriber.DisposeAsync();

    [Fact]
    public async Task The_ensure_opens_and_activates_the_subscriber_before_any_alert_is_raised()
    {
        subscriber.StartEnsuring();

        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Activate) == 1);

        scopes.Latest.CountOf(AlertTargets.Deliver).Should().Be(0);
    }

    [Fact]
    public async Task The_next_ensure_leaves_an_open_scope_alone()
    {
        subscriber.StartEnsuring();
        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Activate) == 1);

        time.Advance(PooledAlertSubscriber.EnsureInterval);
        await scopes.Latest.WhenAsync(transport => transport.ProbeCount >= 1);

        scopes.Transports.Should().ContainSingle();
    }

    [Fact]
    public async Task A_scope_whose_activation_came_back_empty_is_opened_and_activated_again_by_the_next_ensure()
    {
        subscriber.StartEnsuring();
        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Activate) == 1);
        scopes.Latest.Open = false;

        time.Advance(PooledAlertSubscriber.EnsureInterval);

        await scopes.WhenOpenedAsync(2);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Activate) == 1);
    }

    [Fact]
    public async Task An_alert_that_meets_a_gone_scope_is_delivered_on_a_fresh_scope_instead_of_being_dropped()
    {
        subscriber.StartEnsuring();
        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Activate) == 1);
        scopes.Latest.Fails = (target, _) => target == AlertTargets.Deliver
            ? new PoolCallException(PluginCallCodes.InstanceUnknown, "The scope is not running in the pool.")
            : null;

        await subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert("front-door"), CancellationToken.None);

        await scopes.WhenOpenedAsync(2);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Deliver) == 1);
        scopes.Latest.CountOf(AlertTargets.Activate).Should().Be(1);
    }

    [Fact]
    public async Task A_type_that_is_not_placed_in_a_pool_is_ensured_without_opening_anything()
    {
        assignments.Unassign(TypeId);

        subscriber.StartEnsuring();
        time.Advance(PooledAlertSubscriber.EnsureInterval);
        await subscriber.EnsureAsync(CancellationToken.None);

        scopes.Transports.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scope_the_pool_cannot_be_asked_about_is_kept_by_the_ensure()
    {
        subscriber.StartEnsuring();
        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Activate) == 1);
        scopes.Latest.Answers = false;

        time.Advance(PooledAlertSubscriber.EnsureInterval);
        await scopes.Latest.WhenAsync(transport => transport.ProbeCount >= 1);

        scopes.Transports.Should().ContainSingle();
    }

    [Fact]
    public async Task The_subscriber_opens_a_scope_of_the_alert_subscriber_kind()
    {
        subscriber.StartEnsuring();
        await scopes.WhenOpenedAsync(1);

        scopes.Requests.Should().ContainSingle().Which.Kind.Should().Be(Reeve.PluginHost.Grains.ScopeKind.AlertSubscriber);
    }

    [Fact]
    public async Task An_alert_raised_while_the_pool_is_away_is_delivered_when_the_pool_connects_within_the_bound()
    {
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        roster.NextConnectionAsync(Arg.Any<CancellationToken>()).Returns(call => connection.Task.WaitAsync(call.Arg<CancellationToken>()));
        roster.Connected().Returns([]);
        scopes.FailOpens = 1;

        await subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert("front-door"), CancellationToken.None);
        connection.SetResult();

        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Deliver) == 1);
    }

    [Fact]
    public async Task An_alert_raised_while_the_pool_is_away_waits_for_this_replica_to_register_with_the_pool_that_connected_again()
    {
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        roster.NextConnectionAsync(Arg.Any<CancellationToken>()).Returns(call => connection.Task.WaitAsync(call.Arg<CancellationToken>()));
        roster.Connected().Returns([]);
        var registering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registrations.RegisterNowAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            registering.TrySetResult();
            return registered.Task.WaitAsync(call.Arg<CancellationToken>());
        });
        scopes.FailOpens = 1;

        await subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert("front-door"), CancellationToken.None);
        connection.SetResult();
        await registering.Task.WaitAsync(TimeSpan.FromSeconds(30));

        scopes.Requests.Should().ContainSingle();
        registered.SetResult();
        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Deliver) == 1);
        scopes.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_alert_raised_while_the_pool_is_away_is_dropped_when_it_does_not_connect_within_the_bound_and_the_next_alert_is_delivered()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        roster.NextConnectionAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            waiting.TrySetResult();
            return new TaskCompletionSource().Task.WaitAsync(call.Arg<CancellationToken>());
        });
        roster.Connected().Returns([]);
        scopes.FailOpens = 1;

        await subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert("dropped"), CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(PooledAlertSubscriber.DeliveryBound);
        await subscriber.OnAlertRaisedAsync(PooledAlertRig.Alert("delivered"), CancellationToken.None);

        await scopes.WhenOpenedAsync(1);
        await scopes.Latest.WhenAsync(transport => transport.CountOf(AlertTargets.Deliver) == 1);
        scopes.Transports.Should().ContainSingle();
        scopes.Latest.Calls.Where(call => call.Target == AlertTargets.Deliver).Select(call => ((AlertDeliveryRequest)call.Request).Alert.Code).Should().Equal("delivered");
    }
}
