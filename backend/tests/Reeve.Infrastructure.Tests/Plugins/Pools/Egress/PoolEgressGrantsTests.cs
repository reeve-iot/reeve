using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class PoolEgressGrantsTests
{
    private static readonly PoolReplicaId Replica = PoolReplicaId.New();

    private static PluginEgressGate NewGate(Guid instanceId) => new(
        new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), false),
        "p.type", instanceId, NullLogger.Instance, new OpenEgressAlerts(), null, 1024);

    private static PooledBinding BindingWithGate(Guid? instanceId = null)
    {
        var id = instanceId ?? Guid.NewGuid();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<PluginEgressGate>().Returns(NewGate(id));
        return new PooledBinding(id, Replica, host);
    }

    private static PoolEgressGrants NewGrants() => new(NullLogger<PoolEgressGrants>.Instance);

    private static PoolEgressGrant? Authenticate(PoolEgressGrants grants, PoolEgressCredentials credentials) =>
        grants.Authenticate(Encoding.UTF8.GetBytes(credentials.Username), Encoding.UTF8.GetBytes(credentials.Password));

    private static async Task<bool> CancelledWithin(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        return await Task.WhenAny(cancelled.Task, Task.Delay(TimeSpan.FromSeconds(30))) == cancelled.Task;
    }

    [Fact]
    public void An_instance_without_the_gate_gets_no_credentials()
    {
        var binding = new PooledBinding(Guid.NewGuid(), Replica, Substitute.For<IPluginHostServices>());

        NewGrants().Open(binding).Should().BeNull();
    }

    [Fact]
    public void The_credentials_of_an_open_grant_authenticate_and_any_other_password_does_not()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();

        var credentials = grants.Open(binding)!;

        credentials.Username.Should().Be(binding.InstanceId.ToString("N"));
        Convert.FromBase64String(credentials.Password.Replace('-', '+').Replace('_', '/') + "=").Should().HaveCount(32);
        credentials.Password.Should().NotContain("=");
        Authenticate(grants, credentials).Should().NotBeNull().And.Match<PoolEgressGrant>(grant => grant.InstanceId == binding.InstanceId);
        Authenticate(grants, credentials with { Password = credentials.Password + "x" }).Should().BeNull();
        Authenticate(grants, credentials with { Password = "" }).Should().BeNull();
        Authenticate(grants, credentials with { Username = Guid.NewGuid().ToString("N") }).Should().BeNull();
    }

    [Fact]
    public void Opening_again_gives_a_new_password_and_the_old_one_is_refused()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var first = grants.Open(binding)!;
        var firstGrant = Authenticate(grants, first)!;

        var second = grants.Open(binding)!;

        second.Username.Should().Be(first.Username);
        second.Password.Should().NotBe(first.Password);
        Authenticate(grants, first).Should().BeNull();
        Authenticate(grants, second).Should().NotBeNull().And.NotBeSameAs(firstGrant);
        firstGrant.TryEnter().Should().BeFalse("the replaced grant is closed");
    }

    [Fact]
    public async Task Closing_a_grant_cancels_its_connections_and_refuses_its_credentials()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var credentials = grants.Open(binding)!;
        var grant = Authenticate(grants, credentials)!;
        grant.TryEnter().Should().BeTrue();

        grants.Close(binding);

        Authenticate(grants, credentials).Should().BeNull();
        grant.TryEnter().Should().BeFalse();
        (await CancelledWithin(grant.Closed)).Should().BeTrue("closing the grant cancels what is registered on Closed");
    }

    [Fact]
    public async Task An_unbound_binding_closes_its_grant_and_leaves_that_of_another_binding_of_the_instance()
    {
        var grants = NewGrants();
        var id = Guid.NewGuid();
        var older = BindingWithGate(id);
        var newer = BindingWithGate(id);
        var olderCredentials = grants.Open(older)!;
        var newerCredentials = grants.Open(newer)!;
        var olderGrant = Authenticate(grants, olderCredentials)!;
        var newerGrant = Authenticate(grants, newerCredentials)!;

        grants.Unbound(older);

        (await CancelledWithin(olderGrant.Closed)).Should().BeTrue();
        Authenticate(grants, olderCredentials).Should().BeNull();
        Authenticate(grants, newerCredentials).Should().BeSameAs(newerGrant);
        newerGrant.Closed.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Closing_returns_while_a_callback_on_the_closed_token_is_still_running()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var grant = Authenticate(grants, grants.Open(binding)!)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = grant.Closed.Register(() =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
        });

        try
        {
            grants.Close(binding);

            (await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(entered.Task, "the callback must run after the close");
            Authenticate(grants, new PoolEgressCredentials("x", "y")).Should().BeNull();
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void The_connection_after_the_limit_is_not_let_in_and_one_is_let_in_after_an_exit()
    {
        var grants = NewGrants();
        var grant = Authenticate(grants, grants.Open(BindingWithGate())!)!;
        for (var i = 0; i < PoolEgressLimits.MaxConnectionsPerInstance; i++)
        {
            grant.TryEnter().Should().BeTrue();
        }

        grant.TryEnter().Should().BeFalse();
        grant.Exit();

        grant.TryEnter().Should().BeTrue();
        grant.TryEnter().Should().BeFalse();
    }

    [Fact]
    public void An_exit_without_an_entry_does_not_make_room_beyond_the_limit()
    {
        var grants = NewGrants();
        var grant = Authenticate(grants, grants.Open(BindingWithGate())!)!;

        grant.Exit();
        grant.Exit();

        for (var i = 0; i < PoolEgressLimits.MaxConnectionsPerInstance; i++)
        {
            grant.TryEnter().Should().BeTrue();
        }

        grant.TryEnter().Should().BeFalse();
    }

    [Fact]
    public void The_credentials_never_print_their_password()
    {
        var credentials = new PoolEgressCredentials("instance-user", "s3cret-value");

        credentials.ToString().Should().Contain("instance-user").And.Contain("***").And.NotContain("s3cret-value");
    }
}
