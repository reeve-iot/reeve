using System.Text.Json;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostBootstrap;

namespace Reeve.Infrastructure.Tests.Workloads;

internal static class GatewaySettingsDoubles
{
    public static IWorkloadGatewaySettingsReader Reader(
        string? manualExternalGatewayUrl = null, string? dockerGatewayUrl = null)
        => Answering(GatewaySettingsRow.From(
            Reeve.Tests.Shared.GatewaySettingsRowData.Row(manualExternalGatewayUrl, dockerGatewayUrl)));

    public static IWorkloadGatewaySettingsReader Json(string rowJson)
        => Answering(GatewaySettingsRow.From(JsonSerializer.Deserialize<JsonElement>(rowJson)));

    public static IWorkloadGatewaySettingsReader Answering(GatewaySettingsRow row)
    {
        var reader = Substitute.For<IWorkloadGatewaySettingsReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(row);
        return reader;
    }
}
