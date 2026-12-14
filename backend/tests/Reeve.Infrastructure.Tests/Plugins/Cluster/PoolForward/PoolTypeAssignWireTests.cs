using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PoolTypeAssignWireTests
{
    [Theory]
    [InlineData(CapabilityCaller.Actor)]
    [InlineData(CapabilityCaller.System)]
    public void An_assignment_request_carries_the_actor_and_the_caller_across_the_wire(CapabilityCaller caller)
    {
        var actor = Guid.NewGuid();

        var read = PoolTypeForwardWire.ReadAssignRequest(PoolTypeForwardWire.WriteAssignRequest(new PoolTypeAssignRequest(actor, caller)));

        (read.ActorUserId, read.Caller).Should().Be((actor, caller));
    }

    [Theory]
    [InlineData("{\"caller\":\"Actor\"}")]
    [InlineData("{\"actorUserId\":\"00000000-0000-0000-0000-000000000000\",\"caller\":\"Actor\"}")]
    [InlineData("{\"actorUserId\":\"6f1d3f0e-4c64-4d0a-9f55-2f3a8b0f3a11\",\"caller\":\"Actor\",\"extra\":1}")]
    [InlineData("null")]
    public void An_assignment_request_without_an_actor_or_with_an_unknown_member_is_refused(string json)
    {
        var body = JsonDocument.Parse(json).RootElement.Clone();

        var read = () => PoolTypeForwardWire.ReadAssignRequest(body);

        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("{\"actorUserId\":\"6f1d3f0e-4c64-4d0a-9f55-2f3a8b0f3a11\",\"caller\":0}")]
    [InlineData("{\"actorUserId\":\"6f1d3f0e-4c64-4d0a-9f55-2f3a8b0f3a11\",\"caller\":1}")]
    [InlineData("{\"actorUserId\":\"6f1d3f0e-4c64-4d0a-9f55-2f3a8b0f3a11\",\"caller\":\"Nobody\"}")]
    public void An_assignment_request_whose_caller_is_not_a_known_name_is_refused(string json)
    {
        var body = JsonDocument.Parse(json).RootElement.Clone();

        var read = () => PoolTypeForwardWire.ReadAssignRequest(body);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void An_assignment_answer_is_an_empty_object_that_reads_back()
    {
        var written = PoolTypeForwardWire.WriteAssignAnswer();

        written.GetRawText().Should().Be("{}");
        PoolTypeForwardWire.ReadAssignAnswer(written).Should().NotBeNull();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"extra\":1}")]
    public void An_assignment_answer_that_is_not_an_empty_object_is_refused(string json)
    {
        var body = JsonDocument.Parse(json).RootElement.Clone();

        var read = () => PoolTypeForwardWire.ReadAssignAnswer(body);

        read.Should().Throw<JsonException>();
    }
}
