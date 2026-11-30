using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadCommandReviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Fact]
    public void EnvelopeFactory_derives_the_messageId_from_the_row_id()
    {
        var row = WorkloadCommand.Create(Guid.NewGuid(), Instance, "turnOn", Guid.NewGuid(), "{\"x\":1}", Now);

        var envelope = WorkloadCommandEnvelopeFactory.ForRow(row);

        envelope.Type.Should().Be(SessionFrameType.Command);
        envelope.MessageId.Should().Be(row.Id.ToString(), "a redelivery must carry the SAME id so the sidecar de-dups");
        var command = SessionProtocol.TryReadPayload<AdapterCommand>(envelope);
        command.IsSuccess.Should().BeTrue();
        command.Payload!.CommandKind.Should().Be("turnOn");
        command.Payload.CorrelationId.Should().Be(row.CorrelationId);
    }
}
