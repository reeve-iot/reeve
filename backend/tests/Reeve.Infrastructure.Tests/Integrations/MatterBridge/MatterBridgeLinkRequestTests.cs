using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Integrations;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeLinkRequestTests
{
    private readonly IMatterBridgeIntegrationHost host = Substitute.For<IMatterBridgeIntegrationHost>();

    [Fact]
    public async Task A_link_that_does_not_run_answers_not_connected()
    {
        host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("not started"));

        (await AskAsync(MatterBridgeLinkVerb.OpenWindow)).Result.Should().Be(MatterBridgeLinkResult.NotConnected);
    }

    [Fact]
    public async Task A_bridge_that_does_not_confirm_answers_unconfirmed()
    {
        host.RotatePairingCodeAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new MatterBridgeCommandUnconfirmedException("silent"));

        (await AskAsync(MatterBridgeLinkVerb.RotateCode)).Result.Should().Be(MatterBridgeLinkResult.Unconfirmed);
    }

    [Fact]
    public async Task A_database_fault_is_not_read_as_a_missing_link()
    {
        host.ResyncExposureAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("transient", new NpgsqlException("connection lost")));

        await FluentActions.Awaiting(() => AskAsync(MatterBridgeLinkVerb.Rebuild)).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task The_request_and_the_confirmed_state_survive_the_trip_between_replicas()
    {
        var state = new MatterBridgeCommissioningState(
            Commissioned: false, WindowOpen: true, VendorId: 0xFFF1, ProductId: 0x8001,
            WindowKind: "enhanced", QrCodePayload: "MT:FRESH", ManualPairingCode: "1234-567-8901");
        host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).Returns(state);

        var opened = await AskOverTheWireAsync(new MatterBridgeLinkRequest(MatterBridgeLinkVerb.OpenWindow));
        var removed = await AskOverTheWireAsync(new MatterBridgeLinkRequest(MatterBridgeLinkVerb.RemoveFabric, 3));

        opened.State.Should().BeEquivalentTo(state);
        removed.Should().Be(new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed));
        await host.Received(1).RemoveFabricAsync(3, Arg.Any<CancellationToken>());
    }

    private Task<MatterBridgeLinkAnswer> AskAsync(MatterBridgeLinkVerb verb) =>
        new MatterBridgeLinkRequestHandler(host).HandleAsync(new MatterBridgeLinkRequest(verb), CancellationToken.None);

    private async Task<MatterBridgeLinkAnswer> AskOverTheWireAsync(MatterBridgeLinkRequest request)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(new MatterBridgeLinkRequestHandler(host))
            .BuildServiceProvider();
        var route = ReplicaRequestRoute.To<MatterBridgeLinkRequestHandler, MatterBridgeLinkRequest, MatterBridgeLinkAnswer>();
        var answer = await route.Answer(services, JsonSerializer.Serialize(request, ClusterBus.JsonOptions));
        return JsonSerializer.Deserialize<MatterBridgeLinkAnswer>(answer!, ClusterBus.JsonOptions)!;
    }
}
