using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class ClientWebSocketGatewayUpgradeProbeTests
{
    private static readonly ClientWebSocketGatewayUpgradeProbe Probe =
        new(NullLogger<ClientWebSocketGatewayUpgradeProbe>.Instance, TimeSpan.FromSeconds(5), Reeve.Infrastructure.Security.HostTlsTrust.None, new FakeTimeProvider());

    [Fact]
    public async Task A_status_at_the_base_url_leaves_the_upgrade_unchecked()
    {
        await using var gateway = FakeGateway.Start("404 Not Found");

        var outcome = await Probe.TryUpgradeAsync(Address(gateway.Port), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        outcome.Reachable.Should().BeTrue();
        outcome.UpgradeSupported.Should().BeNull("the probe never dialled the workload's WebSocket route");
        outcome.Detail.Should().Contain("404");
    }

    [Fact]
    public async Task A_101_whose_accept_header_does_not_validate_reads_as_a_failed_handshake()
    {
        await using var gateway = FakeGateway.Start(FakeGateway.UpgradeBadAccept);

        var outcome = await Probe.TryUpgradeAsync(Address(gateway.Port), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        outcome.Reachable.Should().BeTrue();
        outcome.UpgradeSupported.Should().BeFalse();
        outcome.Detail.Should().Contain("101");
    }

    [Fact]
    public async Task A_gateway_that_never_answers_reads_as_unreachable_rather_than_throwing()
    {
        await using var gateway = FakeGateway.Start(FakeGateway.Silent);
        var time = new FakeTimeProvider();
        var probe = new ClientWebSocketGatewayUpgradeProbe(
            NullLogger<ClientWebSocketGatewayUpgradeProbe>.Instance, TimeSpan.FromMilliseconds(500), Reeve.Infrastructure.Security.HostTlsTrust.None, time);

        var probing = probe.TryUpgradeAsync(Address(gateway.Port), CancellationToken.None);
        await gateway.HandshakeRead.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(TimeSpan.FromMilliseconds(500));
        var outcome = await probing.WaitAsync(TimeSpan.FromSeconds(30));

        outcome.Reachable.Should().BeFalse();
        outcome.UpgradeSupported.Should().BeFalse();
    }

    private static Uri Address(int port) => new($"ws://127.0.0.1:{port}/");
}
