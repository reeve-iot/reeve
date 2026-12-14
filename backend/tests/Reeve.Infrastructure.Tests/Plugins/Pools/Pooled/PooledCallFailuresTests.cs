using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledCallFailuresTests
{
    private const string TypeId = "reeve.fixture";
    private const string Garage = "garage";

    private static readonly DateTimeOffset Ended = new(2026, 3, 1, 8, 30, 15, TimeSpan.Zero);

    [Fact]
    public void A_pool_not_running_for_a_pool_that_connects_from_outside_is_not_connected_and_keeps_the_code()
    {
        var failure = new PoolFailures().PoolNotRunning(Garage);

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Be("The pool 'garage' that runs this plugin is not connected.");
    }

    [Fact]
    public void A_session_ended_mapped_for_a_pool_that_connects_from_outside_is_not_connected()
    {
        var failure = new PoolFailures().Map(new PoolCallException(PoolCallCodes.SessionEnded, "gone"), Garage);

        failure.Should().BeOfType<PooledPluginCallException>().Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Be("The pool 'garage' that runs this plugin is not connected.");
    }

    [Fact]
    public void Any_other_code_mapped_keeps_its_own_text_for_every_pool()
    {
        var failure = new PoolFailures().Map(new PoolCallException(PluginCallCodes.PluginFailed, "it threw"), Garage);

        failure.Should().BeOfType<PooledPluginCallException>().Which.Message.Should().Be("it threw");
    }

    [Fact]
    public void The_health_text_of_a_pool_published_since_the_boot_says_when_its_last_session_ended()
    {
        new PoolFailures().PoolNotRunningHealth(Garage, new PoolPresence(null, Ended, true))
            .Should().Be("The pool 'garage' that runs this plugin is not connected. Its last session ended at 2026-03-01 08:30:15Z.");
    }

    [Fact]
    public void The_health_text_of_a_pool_never_published_says_it_has_not_connected_since_the_backend_started()
    {
        new PoolFailures().PoolNotRunningHealth(Garage, new PoolPresence(null, Ended, false))
            .Should().Be("The pool 'garage' that runs this plugin is not connected. It has not connected since the backend started.");
    }

    [Fact]
    public void A_start_without_a_pool_that_connects_from_outside_says_not_connected_and_keeps_the_code()
    {
        var failure = PooledCallFailures.PoolNotConnectedForStart(TypeId, Garage);

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain("while the pool 'garage' is not connected").And.NotContain("not running ").And.NotContain("within");
    }

    [Fact]
    public void A_missing_proxy_address_is_a_failed_start_that_is_neither_a_lost_pool_nor_a_verdict()
    {
        var failure = PooledCallFailures.ProxyAddressMissing(TypeId, Garage);

        failure.Code.Should().Be(PooledCallFailures.EgressProxyNotConfigured);
        PooledCallFailures.MetNoPool(failure).Should().BeFalse();
        PooledCallFailures.MetNoPoolAtOpen(failure).Should().BeFalse();
        PooledCallFailures.CarriesNoVersion(failure).Should().BeFalse();
        failure.VerificationProblem.Should().BeNull();
        failure.Message.Should().Be(
            $"The plugin type '{TypeId}' uses network egress and runs in the pool '{Garage}', which connects from outside, "
            + "but no egress proxy address is configured for such pools (Plugins:Pools:EgressProxy).");
    }

    [Theory]
    [InlineData(PoolIds.Default)]
    [InlineData(Garage)]
    public void A_verification_without_a_pool_says_not_connected_for_every_pool(string poolId)
    {
        var failure = new PoolFailures().PoolNotRunningForVerification(TypeId, poolId, "its session ended");

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain($"while the pool '{poolId}' is not connected: its session ended.");
        failure.AwayPoolId.Should().Be(poolId);
    }

    [Theory]
    [InlineData(PoolIds.Default)]
    [InlineData(Garage)]
    public void A_describe_that_overran_names_the_pool(string poolId)
    {
        var failure = new PoolFailures().DescribeOverran(TypeId, poolId, TimeSpan.FromSeconds(30));

        failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        failure.Message.Should().Contain($"the pool '{poolId}' did not describe it within 30 s");
    }

    [Fact]
    public void A_describe_that_ended_with_the_session_of_a_pool_that_connects_from_outside_names_the_pool()
    {
        var failure = new PoolFailures().PoolEndedDuringVerification(TypeId, Garage);

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Contain("the pool 'garage' ended while the type was described or, before that, while its build was listed");
        failure.UnsettledPoolId.Should().Be(Garage);
        failure.Absence.Should().Be(PoolFailures.NotConnectedWords);
    }

    [Fact]
    public void A_pool_not_running_for_the_default_pool_that_connects_is_not_connected_and_carries_the_pool()
    {
        var failure = new PoolFailures().PoolNotRunning(PoolIds.Default);

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Be("The pool 'default' that runs this plugin is not connected.");
        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
    }

    [Fact]
    public void A_session_ended_mapped_for_the_default_pool_that_connects_is_not_connected()
    {
        var failure = new PoolFailures().Map(new PoolCallException(PoolCallCodes.SessionEnded, "gone"), PoolIds.Default);

        failure.Should().BeOfType<PooledPluginCallException>().Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Be("The pool 'default' that runs this plugin is not connected.");
    }

    [Fact]
    public void The_text_of_an_open_for_the_default_pool_that_connects_says_not_connected()
    {
        var failure = new PoolFailures().PoolNotRunningForOpen(PoolIds.Default);

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Be("The pool 'default' that runs this plugin is not connected.");
        new PoolFailures().PoolNotRunningText(PoolIds.Default).Should().Be(failure.Message);
        new PoolFailures().PoolEndedReason(PoolIds.Default).Should().Be("its session ended");
    }

    [Fact]
    public void The_health_text_of_the_default_pool_that_connects_says_when_its_last_session_ended_or_that_it_never_connected()
    {
        new PoolFailures().PoolNotRunningHealth(PoolIds.Default, new PoolPresence(null, Ended, true))
            .Should().Be("The pool 'default' that runs this plugin is not connected. Its last session ended at 2026-03-01 08:30:15Z.");
        new PoolFailures().PoolNotRunningHealth(PoolIds.Default, new PoolPresence(null, Ended, false))
            .Should().Be("The pool 'default' that runs this plugin is not connected. It has not connected since the backend started.");
    }

    [Fact]
    public void A_verification_without_the_default_pool_that_connects_says_not_connected_and_carries_the_pool()
    {
        var failure = new PoolFailures().PoolNotRunningForVerification(TypeId, PoolIds.Default, "its session ended");

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain("while the pool 'default' is not connected: its session ended.");
        failure.AwayPoolId.Should().Be(PoolIds.Default);
    }

    [Fact]
    public void A_describe_that_overran_in_the_default_pool_that_connects_carries_the_pool()
    {
        var failure = new PoolFailures().DescribeOverran(TypeId, PoolIds.Default, TimeSpan.FromSeconds(30));

        failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
    }

    [Fact]
    public void A_describe_that_ended_with_the_session_of_the_default_pool_that_connects_names_the_pool()
    {
        var failure = new PoolFailures().PoolEndedDuringVerification(TypeId, PoolIds.Default);

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Message.Should().Contain("the pool 'default' ended while the type was described or, before that, while its build was listed");
        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
    }
}
