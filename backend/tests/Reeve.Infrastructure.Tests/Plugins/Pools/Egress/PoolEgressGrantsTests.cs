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
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private static readonly PoolReplicaId Replica = PoolReplicaId.New();

    private static PluginEgressGate NewGate(Guid instanceId) => new(
        new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), false),
        "p.type", instanceId, instanceId, NullLogger.Instance, new OpenEgressAlerts(), null, 1024);

    private static PooledBinding BindingWithGate(Guid? instanceId = null)
    {
        var id = instanceId ?? Guid.NewGuid();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<PluginEgressGate>().Returns(NewGate(id));
        return new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, Replica, host);
    }

    private static PoolEgressGrants NewGrants() => new(NullLogger<PoolEgressGrants>.Instance);

    private static PoolEgressGrant? Authenticate(
        PoolEgressGrants grants, PoolEgressListener listener, PoolEgressCredentials credentials) =>
        grants.Authenticate(listener, Encoding.UTF8.GetBytes(credentials.Username), Encoding.UTF8.GetBytes(credentials.Password));

    private static string SwapCharacter(string value, int index) =>
        string.Concat(value.AsSpan(0, index), value[index] == 'A' ? "B" : "A", value.AsSpan(index + 1));

    private static async Task<bool> CancelledWithin(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        try
        {
            await cancelled.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    [Fact]
    public void A_grant_of_the_default_pool_does_not_authenticate_as_a_network_grant_and_the_reverse()
    {
        var grants = NewGrants();
        var loopback = grants.Open(BindingWithGate(), PoolEgressListener.Loopback)!;
        var network = grants.Open(BindingWithGate(), PoolEgressListener.Network)!;

        (Authenticate(grants, PoolEgressListener.Loopback, loopback) is not null).Should().BeTrue("the credentials are accepted");
        (Authenticate(grants, PoolEgressListener.Network, loopback) is null).Should().BeTrue("the credentials are refused");
        (Authenticate(grants, PoolEgressListener.Network, network) is not null).Should().BeTrue("the credentials are accepted");
        (Authenticate(grants, PoolEgressListener.Loopback, network) is null).Should().BeTrue("the credentials are refused");
    }

    [Fact]
    public void An_instance_without_the_gate_gets_no_credentials()
    {
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), Replica, Substitute.For<IPluginHostServices>());

        (NewGrants().Open(binding, PoolEgressListener.Loopback) is null).Should().BeTrue("no credentials are made");
    }

    [Fact]
    public void The_credentials_of_an_open_grant_authenticate_and_any_other_password_does_not()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();

        var credentials = grants.Open(binding, PoolEgressListener.Loopback)!;

        credentials.Username.Should().Be(binding.SubjectId.ToString("N"));
        Convert.FromBase64String(credentials.Password.Replace('-', '+').Replace('_', '/') + "=").Should().HaveCount(32);
        credentials.Password.Contains('=').Should().BeFalse("the password is unpadded base64url");
        (Authenticate(grants, PoolEgressListener.Loopback, credentials)?.SubjectId == binding.SubjectId).Should().BeTrue("the credentials are accepted and belong to the instance");
        (Authenticate(grants, PoolEgressListener.Loopback, credentials with { Password = credentials.Password + "x" }) is null).Should().BeTrue("the credentials are refused");
        (Authenticate(grants, PoolEgressListener.Loopback, credentials with { Password = SwapCharacter(credentials.Password, credentials.Password.Length - 1) }) is null).Should().BeTrue("the credentials are refused");
        (Authenticate(grants, PoolEgressListener.Loopback, credentials with { Password = SwapCharacter(credentials.Password, 0) }) is null).Should().BeTrue("the credentials are refused");
        (Authenticate(grants, PoolEgressListener.Loopback, credentials with { Password = "" }) is null).Should().BeTrue("the credentials are refused");
        (Authenticate(grants, PoolEgressListener.Loopback, credentials with { Username = Guid.NewGuid().ToString("N") }) is null).Should().BeTrue("the credentials are refused");
    }

    [Fact]
    public void Opening_a_binding_twice_is_refused()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var first = grants.Open(binding, PoolEgressListener.Loopback)!;

        var act = () => grants.Open(binding, PoolEgressListener.Loopback);

        act.Should().Throw<InvalidOperationException>().WithMessage("The binding already has an egress grant.");
        (Authenticate(grants, PoolEgressListener.Loopback, first) is not null).Should().BeTrue("the credentials are accepted");
    }

    [Fact]
    public void Another_binding_of_the_same_instance_gets_its_own_password_and_closing_one_refuses_only_its_own()
    {
        var grants = NewGrants();
        var id = Guid.NewGuid();
        var older = BindingWithGate(id);
        var newer = BindingWithGate(id);
        var olderCredentials = grants.Open(older, PoolEgressListener.Loopback)!;
        var newerCredentials = grants.Open(newer, PoolEgressListener.Loopback)!;

        newerCredentials.Username.Should().Be(olderCredentials.Username);
        (newerCredentials.Password == olderCredentials.Password).Should().BeFalse("each binding draws its own password");
        var olderGrant = Authenticate(grants, PoolEgressListener.Loopback, olderCredentials)!;
        var newerGrant = Authenticate(grants, PoolEgressListener.Loopback, newerCredentials)!;
        ReferenceEquals(newerGrant, olderGrant).Should().BeFalse("each binding has a grant of its own");

        grants.Close(older);

        (Authenticate(grants, PoolEgressListener.Loopback, olderCredentials) is null).Should().BeTrue("the credentials are refused");
        ReferenceEquals(Authenticate(grants, PoolEgressListener.Loopback, newerCredentials), newerGrant).Should().BeTrue("the credentials still reach the other binding's grant");
        olderGrant.TryEnter().Should().BeFalse();
        newerGrant.TryEnter().Should().BeTrue();
    }

    [Fact]
    public async Task Closing_a_grant_cancels_its_connections_and_refuses_its_credentials()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var credentials = grants.Open(binding, PoolEgressListener.Loopback)!;
        var grant = Authenticate(grants, PoolEgressListener.Loopback, credentials)!;
        grant.TryEnter().Should().BeTrue();

        grants.Close(binding);

        (Authenticate(grants, PoolEgressListener.Loopback, credentials) is null).Should().BeTrue("the credentials are refused");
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
        var olderCredentials = grants.Open(older, PoolEgressListener.Loopback)!;
        var newerCredentials = grants.Open(newer, PoolEgressListener.Loopback)!;
        var olderGrant = Authenticate(grants, PoolEgressListener.Loopback, olderCredentials)!;
        var newerGrant = Authenticate(grants, PoolEgressListener.Loopback, newerCredentials)!;

        grants.Unbound(older);

        (await CancelledWithin(olderGrant.Closed)).Should().BeTrue();
        (Authenticate(grants, PoolEgressListener.Loopback, olderCredentials) is null).Should().BeTrue("the credentials are refused");
        ReferenceEquals(Authenticate(grants, PoolEgressListener.Loopback, newerCredentials), newerGrant).Should().BeTrue("the credentials still reach the other binding's grant");
        newerGrant.Closed.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Closing_returns_while_a_callback_on_the_closed_token_is_still_running()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var credentials = grants.Open(binding, PoolEgressListener.Loopback)!;
        var grant = Authenticate(grants, PoolEgressListener.Loopback, credentials)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<(bool Authenticated, bool Entered)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var registration = grant.Closed.Register(() =>
        {
            observed.TrySetResult((Authenticate(grants, PoolEgressListener.Loopback, credentials) is not null, grant.TryEnter()));
            entered.TrySetResult();
            release.Wait(HangGuard);
        });

        try
        {
            var closing = Task.Run(() => grants.Close(binding));

            await FluentActions.Awaiting(() => closing.WaitAsync(HangGuard)).Should().NotThrowAsync<TimeoutException>("closing must not wait for callbacks on the closed token");
            await FluentActions.Awaiting(() => entered.Task.WaitAsync(HangGuard)).Should().NotThrowAsync<TimeoutException>("the callback must run after the close");
            var seen = await observed.Task.WaitAsync(HangGuard);
            seen.Authenticated.Should().BeFalse("the credentials are refused before the cancel is requested");
            seen.Entered.Should().BeFalse("no connection is let in before the cancel is requested");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void Closed_is_already_cancelled_when_close_returns()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var grant = Authenticate(grants, PoolEgressListener.Loopback, grants.Open(binding, PoolEgressListener.Loopback)!)!;

        grants.Close(binding);

        grant.Closed.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void Closed_credentials_are_refused_by_the_grant_itself()
    {
        var grants = NewGrants();
        var binding = BindingWithGate();
        var credentials = grants.Open(binding, PoolEgressListener.Loopback)!;
        var grant = Authenticate(grants, PoolEgressListener.Loopback, credentials)!;
        var username = Encoding.UTF8.GetBytes(credentials.Username);
        var password = Encoding.UTF8.GetBytes(credentials.Password);
        grant.Matches(PoolEgressListener.Loopback, username, password).Should().BeTrue();

        grants.Close(binding);

        grant.Matches(PoolEgressListener.Loopback, username, password).Should().BeFalse();
        grant.Matches(PoolEgressListener.Loopback, username, new byte[password.Length]).Should().BeFalse("a zeroed password is not accepted either");
    }

    [Fact]
    public void The_connection_after_the_limit_is_not_let_in_and_one_is_let_in_after_an_exit()
    {
        var grants = NewGrants();
        var grant = Authenticate(grants, PoolEgressListener.Loopback, grants.Open(BindingWithGate(), PoolEgressListener.Loopback)!)!;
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
    public void An_exit_without_an_entry_is_refused_and_leaves_the_count_unchanged()
    {
        var grants = NewGrants();
        var grant = Authenticate(grants, PoolEgressListener.Loopback, grants.Open(BindingWithGate(), PoolEgressListener.Loopback)!)!;

        var act = grant.Exit;

        act.Should().Throw<InvalidOperationException>().WithMessage("Exit without a matching enter.");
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
