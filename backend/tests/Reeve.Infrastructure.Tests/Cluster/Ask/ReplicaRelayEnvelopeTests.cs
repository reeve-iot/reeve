using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Infrastructure.Tests.Cluster.Ask;

public sealed class ReplicaRelayEnvelopeTests
{
    private const string Marker = "marker-7f3a9c";

    private readonly ReplicaRelayEnvelope envelope = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void A_sealed_request_hides_its_body_and_opens_to_what_was_sealed()
    {
        var request = new ReplicaRelayRequest(Guid.NewGuid(), "configflow.submit", Guid.NewGuid(), Marker);

        var bytes = envelope.SealRequest(request);

        Encoding.UTF8.GetString(bytes.Span).Should().NotContain(Marker).And.NotContain("configflow");
        envelope.OpenRequest(bytes).Should().Be(request);
    }

    [Fact]
    public void A_sealed_answer_hides_its_body_and_opens_only_for_its_request()
    {
        var requestId = Guid.NewGuid();

        var bytes = envelope.SealAnswer(new ReplicaRelayAnswer(requestId, ReplicaRelayStatus.Ok, Marker));

        Encoding.UTF8.GetString(bytes.Span).Should().NotContain(Marker);
        envelope.OpenAnswer(bytes, requestId).Should().Be(new ReplicaRelayAnswer(requestId, ReplicaRelayStatus.Ok, Marker));
        envelope.OpenAnswer(bytes, Guid.NewGuid()).Should().BeNull();
    }

    [Fact]
    public void A_sealed_request_does_not_open_as_an_answer_to_itself()
    {
        var request = new ReplicaRelayRequest(Guid.NewGuid(), "configflow.submit", null, Marker);

        envelope.OpenAnswer(envelope.SealRequest(request), request.Id).Should().BeNull();
    }

    [Fact]
    public void Bytes_of_another_format_or_key_ring_do_not_open()
    {
        var request = envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "t", null, "b")).ToArray();
        var otherFormat = (byte[])request.Clone();
        otherFormat[0] = 2;

        envelope.OpenRequest(otherFormat).Should().BeNull();
        new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider()).OpenRequest(request).Should().BeNull();
        envelope.OpenRequest(ReadOnlyMemory<byte>.Empty).Should().BeNull();
    }
}
