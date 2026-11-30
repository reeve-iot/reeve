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
        var opened = envelope.OpenRequest(bytes);
        opened.Should().Be(request with { IssuedAtUtc = opened!.IssuedAtUtc });
        opened.IssuedAtUtc.Should().NotBeNull("the sender stamps when it issued the request");
    }

    [Fact]
    public void A_request_opens_once_so_a_copy_published_again_on_the_relay_is_refused()
    {
        var bytes = envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "plugin.holder", null, Marker));

        envelope.OpenRequest(bytes).Should().NotBeNull();
        envelope.OpenRequest(bytes).Should().BeNull("whoever can write to Redis could otherwise replay a captured door command");
    }

    [Fact]
    public void A_request_older_than_the_window_does_not_open()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T12:00:00Z"));
        var timed = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider(), clock);
        var bytes = timed.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "t", null, "b"));

        clock.Advance(ReplicaRelayEnvelope.MaxRequestAge + TimeSpan.FromSeconds(1));

        timed.OpenRequest(bytes).Should().BeNull();
    }

    [Fact]
    public void A_request_dated_too_far_ahead_does_not_open()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse("2026-11-30T12:00:00Z"));
        var timed = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider(), clock);
        var issued = clock.GetUtcNow() + ReplicaRelayEnvelope.MaxClockAhead + TimeSpan.FromSeconds(1);

        timed.OpenRequest(timed.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "t", null, "b", issued))).Should().BeNull();
    }

    [Fact]
    public void A_request_from_a_replica_that_predates_the_stamp_opens_but_still_only_once()
    {
        var provider = new EphemeralDataProtectionProvider();
        var receiver = new ReplicaRelayEnvelope(provider);
        var legacy = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { id = Guid.NewGuid(), type = "t", expectedProcess = (Guid?)null, body = "b" });
        var protectedJson = provider.CreateProtector(ReplicaRelayEnvelope.ProtectorPurpose, "request").Protect(legacy);
        var bytes = new byte[protectedJson.Length + 1];
        bytes[0] = 1;
        protectedJson.CopyTo(bytes, 1);

        receiver.OpenRequest(bytes).Should().NotBeNull("a mixed-version roll still has senders without the stamp");
        receiver.OpenRequest(bytes).Should().BeNull();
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
