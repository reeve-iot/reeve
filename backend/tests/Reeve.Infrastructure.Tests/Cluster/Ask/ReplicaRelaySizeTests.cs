using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Infrastructure.Tests.Cluster.Ask;

public sealed class ReplicaRelaySizeTests
{
    public static TheoryData<string> Instants =>
    [
        "2026-11-30T12:00:00Z",
        "2026-11-30T12:00:00.1000000Z",
        "2026-11-30T12:00:00.1234567Z",
    ];

    [Theory]
    [MemberData(nameof(Instants))]
    public void The_request_size_is_what_the_seal_produces_at_every_padding_boundary(string instant)
    {
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider(), new FakeTimeProvider(DateTimeOffset.Parse(instant)));

        for (var length = 0; length <= 80; length++)
        {
            var body = new string('a', length);
            envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "plugin.pool-forward", Guid.NewGuid(), body)).Length.Should().Be(
                envelope.SealedRequestSize("plugin.pool-forward", body, processAddressed: true), $"a process-addressed body of {length} characters");
            envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "plugin.pool-forward", null, body)).Length.Should().Be(
                envelope.SealedRequestSize("plugin.pool-forward", body, processAddressed: false), $"a process-less body of {length} characters");
        }
    }

    [Fact]
    public void The_request_size_counts_what_the_escaping_writes()
    {
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());

        foreach (var body in new[] { "\"quoted\"\\", "\u0001\u001f\t\n", "<&>'+", "café 中 \U0001F600" })
        {
            envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "k", Guid.NewGuid(), body)).Length
                .Should().Be(envelope.SealedRequestSize("k", body, true));
            envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "k", null, body)).Length
                .Should().Be(envelope.SealedRequestSize("k", body, false));
        }
    }

    [Fact]
    public void The_answer_size_is_what_the_seal_produces_at_every_padding_boundary()
    {
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());

        for (var length = 0; length <= 80; length++)
        {
            var body = new string('b', length);

            envelope.SealAnswer(new ReplicaRelayAnswer(Guid.NewGuid(), ReplicaRelayStatus.Ok, body)).Length
                .Should().Be(envelope.SealedAnswerSize(body), $"a body of {length} characters");
        }
    }

    [Fact]
    public void A_larger_body_never_seals_smaller()
    {
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());

        envelope.SealedRequestSize("k", new string('a', 4096), true).Should().BeGreaterThan(envelope.SealedRequestSize("k", new string('a', 1024), true));
    }

    public static TheoryData<int> LargeLengths =>
    [
        4095, 4096, 4097,
        65535, 65536, 65537,
        1024 * 1024 - 300, 1024 * 1024 - 1, 1024 * 1024, 1024 * 1024 + 1, 1024 * 1024 + 300,
    ];

    [Theory]
    [MemberData(nameof(LargeLengths))]
    public void The_sizes_are_exact_at_large_lengths_for_both_address_forms_and_for_answers(int length)
    {
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());
        var body = new string('c', length);

        envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "plugin.pool-forward", Guid.NewGuid(), body)).Length
            .Should().Be(envelope.SealedRequestSize("plugin.pool-forward", body, processAddressed: true));
        envelope.SealRequest(new ReplicaRelayRequest(Guid.NewGuid(), "plugin.pool-forward", null, body)).Length
            .Should().Be(envelope.SealedRequestSize("plugin.pool-forward", body, processAddressed: false));
        envelope.SealAnswer(new ReplicaRelayAnswer(Guid.NewGuid(), ReplicaRelayStatus.Ok, body)).Length
            .Should().Be(envelope.SealedAnswerSize(body));
    }
}
