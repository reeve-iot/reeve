using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadCommandPayloadProtectorTests
{
    private const string Dataset = "{\"dataset\":\"0e080000000000010000\",\"setupCode\":\"34970112332\"}";

    [Fact]
    public void A_protected_value_round_trips_through_a_replica_sharing_the_key_ring()
    {
        var keyRing = new EphemeralDataProtectionProvider();
        var writer = new WorkloadCommandPayloadProtector(keyRing);
        var otherReplica = new WorkloadCommandPayloadProtector(keyRing);

        otherReplica.Unprotect(writer.Protect(Dataset)).Should().Be(Dataset);
    }

    [Fact]
    public void The_stored_form_is_a_json_string_that_does_not_contain_the_plaintext()
    {
        var stored = new WorkloadCommandPayloadProtector(new EphemeralDataProtectionProvider()).Protect(Dataset)!;

        stored.Should().NotContain("0e080000000000010000").And.NotContain("34970112332");
        var parse = () => JsonDocument.Parse(stored);
        parse.Should().NotThrow("the column is jsonb, so an opaque value must still be valid JSON");
    }

    [Fact]
    public void A_missing_value_stays_missing()
    {
        var protector = new WorkloadCommandPayloadProtector(new EphemeralDataProtectionProvider());

        protector.Protect(null).Should().BeNull();
        protector.Unprotect(null).Should().BeNull();
    }

    [Fact]
    public void A_replica_with_another_key_ring_cannot_read_the_value()
    {
        var stored = new WorkloadCommandPayloadProtector(new EphemeralDataProtectionProvider()).Protect(Dataset);

        var read = () => new WorkloadCommandPayloadProtector(new EphemeralDataProtectionProvider()).Unprotect(stored);

        read.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Theory]
    [InlineData("{\"dataset\":\"0e08\"}")]
    [InlineData("\"plain text\"")]
    [InlineData("not json")]
    public void A_value_the_protector_did_not_write_is_refused_rather_than_passed_through(string stored)
    {
        var protector = new WorkloadCommandPayloadProtector(new EphemeralDataProtectionProvider());

        var read = () => protector.Unprotect(stored);

        read.Should().Throw<InvalidDataException>();
    }
}
