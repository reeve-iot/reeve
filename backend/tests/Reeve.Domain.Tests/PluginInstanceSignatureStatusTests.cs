using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class PluginInstanceSignatureStatusTests
{
    private const string SampleKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    [Fact]
    public void SetSignatureStatus_Verified_persists_the_verifying_key()
    {
        var instance = NewInstance();

        instance.SetSignatureStatus(SignatureStatus.Verified, SampleKey);

        instance.SignatureStatus.Should().Be(SignatureStatus.Verified);
        instance.VerifyingPublicKeyEd25519.Should().Be(SampleKey);
    }

    [Theory]
    [InlineData(SignatureStatus.Unsigned)]
    [InlineData(SignatureStatus.VerificationFailed)]
    [InlineData(SignatureStatus.Unknown)]
    public void SetSignatureStatus_non_Verified_clears_the_verifying_key(SignatureStatus status)
    {
        var instance = NewInstance();
        instance.SetSignatureStatus(SignatureStatus.Verified, SampleKey);

        instance.SetSignatureStatus(status, SampleKey);

        instance.SignatureStatus.Should().Be(status);
        instance.VerifyingPublicKeyEd25519.Should()
            .BeNull(because: "the catalog logic must not see a stale verifying key once verification stops succeeding");
    }

    private static PluginInstance NewInstance() =>
        new(Guid.NewGuid(), "test-plugin", "Test Instance", isEnabled: true, DateTimeOffset.UtcNow);
}
