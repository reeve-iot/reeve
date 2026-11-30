using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadSelfWireKeyTests
{
    private static readonly WorkloadSelfResponse Sample = new()
    {
        InstanceId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ModuleId = "acme.zwave",
        WorkloadId = "controller",
        SpecHash = "sha256:abc",
        AppVersion = "1.2.3",
        GatewayUrl = "ws://gw",
        BackendBaseUrl = "https://reeve.example.com",
        Parameters = new Dictionary<string, string?> { ["logLevel"] = "debug" },
        SiblingWorkloadHosts = new Dictionary<string, string> { ["paired"] = "acme-zwave-paired-0a1b2c3d" },
    };

    private static IReadOnlyList<string> SerializedKeys()
    {
        var json = JsonSerializer.Serialize(Sample, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        return JsonDocument.Parse(json).RootElement
            .EnumerateObject()
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void The_self_projection_emits_exactly_these_keys()
    {
        SerializedKeys().Should().Equal(
            "appVersion",
            "backendBaseUrl",
            "gatewayUrl",
            "instanceId",
            "moduleId",
            "parameters",
            "siblingWorkloadHosts",
            "specHash",
            "workloadId");
    }

    [Fact]
    public void The_pre_break_key_is_gone_and_is_not_dual_emitted()
    {
        SerializedKeys().Should().NotContain("pluginTypeId");
    }
}
