using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Api.Tests.Workloads;

internal static class GatewaySettingsDoubles
{
    public static IWorkloadGatewaySettingsReader Reader(
        string? manualExternalGatewayUrl = null, string? dockerGatewayUrl = null)
        => Answering(GatewaySettingsRow.From(
            Reeve.Tests.Shared.GatewaySettingsRowData.Row(manualExternalGatewayUrl, dockerGatewayUrl)));

    public static IWorkloadGatewaySettingsReader Answering(GatewaySettingsRow row)
    {
        var reader = Substitute.For<IWorkloadGatewaySettingsReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(row);
        return reader;
    }

    public static GatewayBaseUrlBuilder BaseUrls() => new(Options.Create(new GatewayEndpointOptions()));

    public static ManualGatewayProbe ManualProbe(GatewayUpgradeOutcome outcome)
    {
        var upgrade = Substitute.For<IGatewayUpgradeProbe>();
        upgrade.TryUpgradeAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(outcome);
        return new ManualGatewayProbe(upgrade, NullLogger<ManualGatewayProbe>.Instance);
    }
}
