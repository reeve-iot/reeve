using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class InstanceSpecHostEndpointsTests
{
    private readonly PoolReplicaId replica = PoolReplicaId.New();
    private readonly RecordingSource source = new();

    private PoolHostObserver Observer() =>
        new(replica, [new InstanceSpecHostEndpoints(source)], TimeProvider.System, NullLogger.Instance);

    private static CreateInstanceRequest Create(Guid instanceId) =>
        new(instanceId, Guid.NewGuid(), new Dictionary<string, string> { ["host"] = "10.0.0.5" },
            new ScopeGrant("fixture.plugin", "Plugin.dll", "sha", "replica-a", ["devices.read"], false, [], 2, [], null, 100, null));

    [Fact]
    public async Task A_spec_call_is_answered_with_the_assembled_spec()
    {
        var instanceId = Guid.NewGuid();
        source.Response = new InstanceSpecResponse(Create(instanceId));
        using var observer = Observer();

        var result = await observer.HostCall(new HostCall(null, HostInstanceTargets.Spec, Write(new InstanceSpecRequest(instanceId, "fixture.plugin", "ab12", null, null), PoolPluginJson.Default.InstanceSpecRequest), null, null));

        var answer = JsonSerializer.Deserialize(result.Should().BeOfType<CallResult.Ok>().Subject.Payload.Span, PoolPluginJson.Default.InstanceSpecResponse)!;
        answer.Create.Config.Should().ContainKey("host");
        source.Assembled.Should().ContainSingle().Which.Should().Be((new InstanceSpecRequest(instanceId, "fixture.plugin", "ab12", null, null), replica));
    }

    [Fact]
    public async Task A_refused_spec_reaches_the_pool_as_its_code_and_message()
    {
        source.Refusal = new PoolCallException(InstanceFaults.NotStartable, "The instance is disabled.");
        using var observer = Observer();

        var result = await observer.HostCall(new HostCall(null, HostInstanceTargets.Spec, Write(new InstanceSpecRequest(Guid.NewGuid(), "fixture.plugin", "ab12", null, null), PoolPluginJson.Default.InstanceSpecRequest), null, null));

        var fault = result.Should().BeOfType<CallResult.Failed>().Subject.Fault;
        fault.Code.Should().Be(InstanceFaults.NotStartable);
        fault.Message.Should().Be("The instance is disabled.");
    }

    private static byte[] Write<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) => JsonSerializer.SerializeToUtf8Bytes(value, info);

    private sealed class RecordingSource : IInstanceSpecSource
    {
        public InstanceSpecResponse? Response { get; set; }

        public PoolCallException? Refusal { get; set; }

        public List<(InstanceSpecRequest Request, PoolReplicaId Observer)> Assembled { get; } = [];

        public Task<InstanceSpecResponse> AssembleAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken)
        {
            Assembled.Add((request, observer));
            return Refusal is { } refusal ? Task.FromException<InstanceSpecResponse>(refusal) : Task.FromResult(Response!);
        }
    }
}
