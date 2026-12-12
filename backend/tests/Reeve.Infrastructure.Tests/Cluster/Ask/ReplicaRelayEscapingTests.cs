using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Cluster.Ask;

namespace Reeve.Infrastructure.Tests.Cluster.Ask;

public sealed class ReplicaRelayEscapingTests
{
    private static readonly JsonSerializerOptions OldOptions = new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true };

    public static TheoryData<string> Bodies =>
    [
        "plain",
        "quote \" backslash \\ plus + less < greater > amp & apostrophe '",
        "{\"name\":\"<b>\",\"emoji\":\"\U0001F600\",\"text\":\"café 中文\"}",
        "control \u0001 \u001f tab \t newline \n return \r",
    ];

    private readonly EphemeralDataProtectionProvider keys = new();

    private sealed record OldRequest(
        [property: JsonPropertyName("id"), JsonRequired] Guid Id,
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("expectedProcess")] Guid? ExpectedProcess,
        [property: JsonPropertyName("body"), JsonRequired] string Body,
        [property: JsonPropertyName("issuedAt")] DateTimeOffset? IssuedAt);

    [Theory]
    [MemberData(nameof(Bodies))]
    public void A_request_sealed_with_the_earlier_escaping_opens_to_the_same_body(string body)
    {
        var id = Guid.NewGuid();
        var issued = DateTimeOffset.UtcNow;
        var sealedBytes = Seal("request", JsonSerializer.SerializeToUtf8Bytes(new OldRequest(id, "kind", Guid.NewGuid(), body, issued), OldOptions));

        var opened = new ReplicaRelayEnvelope(keys).OpenRequest(sealedBytes);

        opened.Should().NotBeNull();
        opened!.Body.Should().Be(body);
        opened.Type.Should().Be("kind");
        opened.IssuedAtUtc.Should().Be(issued);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void A_request_sealed_with_the_new_escaping_opens_with_the_earlier_options(string body)
    {
        var request = new ReplicaRelayRequest(Guid.NewGuid(), "kind", Guid.NewGuid(), body);

        var sealedBytes = new ReplicaRelayEnvelope(keys).SealRequest(request);

        var opened = JsonSerializer.Deserialize<OldRequest>(Unseal("request", sealedBytes), OldOptions);
        opened!.Body.Should().Be(body);
        opened.Id.Should().Be(request.Id);
        opened.IssuedAt.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void An_answer_sealed_with_the_earlier_escaping_opens_to_the_same_body(string body)
    {
        var id = Guid.NewGuid();
        var sealedBytes = Seal("answer", JsonSerializer.SerializeToUtf8Bytes(new ReplicaRelayAnswer(id, ReplicaRelayStatus.Ok, body), OldOptions));

        new ReplicaRelayEnvelope(keys).OpenAnswer(sealedBytes, id).Should().Be(new ReplicaRelayAnswer(id, ReplicaRelayStatus.Ok, body));
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void An_answer_sealed_with_the_new_escaping_opens_with_the_earlier_options(string body)
    {
        var id = Guid.NewGuid();

        var sealedBytes = new ReplicaRelayEnvelope(keys).SealAnswer(new ReplicaRelayAnswer(id, ReplicaRelayStatus.Ok, body));

        JsonSerializer.Deserialize<ReplicaRelayAnswer>(Unseal("answer", sealedBytes), OldOptions).Should().Be(new ReplicaRelayAnswer(id, ReplicaRelayStatus.Ok, body));
    }

    [Fact]
    public void The_new_seal_writes_markup_characters_as_themselves()
    {
        var sealedBytes = new ReplicaRelayEnvelope(keys).SealAnswer(new ReplicaRelayAnswer(Guid.NewGuid(), ReplicaRelayStatus.Ok, "<a>&'+"));

        System.Text.Encoding.UTF8.GetString(Unseal("answer", sealedBytes)).Should().Contain("<a>&'+").And.NotContain("\\u00");
    }

    private byte[] Seal(string purpose, byte[] json)
    {
        var protectedJson = keys.CreateProtector(ReplicaRelayEnvelope.ProtectorPurpose, purpose).Protect(json);
        var bytes = new byte[protectedJson.Length + 1];
        bytes[0] = 1;
        protectedJson.CopyTo(bytes, 1);
        return bytes;
    }

    private byte[] Unseal(string purpose, ReadOnlyMemory<byte> bytes) =>
        keys.CreateProtector(ReplicaRelayEnvelope.ProtectorPurpose, purpose).Unprotect(bytes.Span[1..].ToArray());
}
