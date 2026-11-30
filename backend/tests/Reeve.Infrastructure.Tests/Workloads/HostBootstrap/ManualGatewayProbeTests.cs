using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class ManualGatewayProbeTests
{
    private static ManualGatewayProbe Probe(IGatewayUpgradeProbe upgrade)
        => new(upgrade, NullLogger<ManualGatewayProbe>.Instance);

    [Fact]
    public async Task A_faulting_seam_reads_as_unreachable_with_its_message()
    {
        var upgrade = Substitute.For<IGatewayUpgradeProbe>();
        upgrade.TryUpgradeAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("boom"));

        var result = await Probe(upgrade).ProbeAsync("ws://gw.example", CancellationToken.None);

        result.Should().BeEquivalentTo(new
        {
            GatewayReachable = false,
            WebSocketUpgradeSupported = false,
            Message = "boom",
        });
        result.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task A_callers_cancellation_escapes_a_faulting_seam()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var upgrade = Substitute.For<IGatewayUpgradeProbe>();
        upgrade.TryUpgradeAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException(cts.Token));

        var probing = () => Probe(upgrade).ProbeAsync("wss://gw.example", cts.Token);

        await probing.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_refused_url_never_reaches_the_seam()
    {
        var upgrade = Substitute.For<IGatewayUpgradeProbe>();

        var result = await Probe(upgrade).ProbeAsync("wss://gw.ns.svc", CancellationToken.None);

        result.GatewayReachable.Should().BeFalse();
        await upgrade.DidNotReceiveWithAnyArgs().TryUpgradeAsync(default!, default);
    }

    [Theory]
    [InlineData("https://gw.example/", "wss://gw.example/")]
    [InlineData("http://gw.example:8080/p", "ws://gw.example:8080/p")]
    [InlineData("https://gw.example:443/", "wss://gw.example/")]
    [InlineData("wss://gw.example:9443/", "wss://gw.example:9443/")]
    public void The_handshake_dials_a_websocket_scheme(string normalized, string dialled)
        => ManualGatewayProbe.ToWebSocketUri(normalized).ToString().Should().Be(dialled);
}
