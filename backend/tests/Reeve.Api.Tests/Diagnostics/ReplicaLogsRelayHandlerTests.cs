using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Api.Diagnostics;
using Reeve.Api.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Diagnostics;

public sealed class ReplicaLogsRelayHandlerTests
{
    [Fact]
    public async Task Relay_logs_accepts_recovery_self_id_and_rejects_another_replica_id()
    {
        Func<string, CancellationToken, Task<string>>? handler = null;
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.Handle(ReplicaLogsRelayHandler.Kind, Arg.Do<Func<string, CancellationToken, Task<string>>>(value => handler = value))
            .Returns(Substitute.For<IDisposable>());
        var recovery = new RecoveryReplicaIdentity("machine-name");
        var buffer = new StartupLogBuffer();
        buffer.Append(new StartupLogEntry(DateTimeOffset.UtcNow, "Information", "recovery log", null));
        using var hosted = new ReplicaLogsRelayHandler(relay, recovery, buffer);
        await hosted.StartAsync(CancellationToken.None);

        var acceptedJson = await handler!(JsonSerializer.Serialize(new { ReplicaId = "machine-name", Count = 20 }), CancellationToken.None);
        JsonSerializer.Deserialize<SystemReplicaLogsResponse>(acceptedJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!
            .Lines.Should().ContainSingle().Which.Message.Should().Be("recovery log");

        var reject = () => handler(JsonSerializer.Serialize(new { ReplicaId = "machine-name-process-guid", Count = 20 }), CancellationToken.None);
        await reject.Should().ThrowAsync<InvalidOperationException>();
    }
}
