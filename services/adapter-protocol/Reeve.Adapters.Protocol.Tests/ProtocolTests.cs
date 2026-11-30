using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests;

public class ProtocolTests
{
    [Fact]
    public void AdapterTopics_Health_ReturnsCorrectTopic()
    {
        var topic = AdapterTopics.Health("echo", "123");
        topic.Should().Be("reeve/adapters/echo/123/health");
    }

    [Fact]
    public void IsCompatible_ReturnsTrueForSameVersion()
    {
        ProtocolConstants.IsCompatible("1").Should().BeTrue();
    }

    [Fact]
    public void Encryption_RoundTrip_Works()
    {
        var adapter = new AdapterSecretEncryptor();
        var backend = new AdapterSecretEncryptor(adapter.PublicKeyHex);
        var secret = "super-secret-key-123";

        var encrypted = backend.Encrypt(secret, adapter.PublicKeyHex);
        var decrypted = adapter.Decrypt(encrypted);

        decrypted.Should().Be(secret);
    }

    [Fact]
    public void Encryption_DifferentInstances_CannotDecrypt()
    {
        var adapter1 = new AdapterSecretEncryptor();
        var adapter2 = new AdapterSecretEncryptor();
        var backend = new AdapterSecretEncryptor(adapter1.PublicKeyHex);
        var secret = "super-secret-key-123";

        var encrypted = backend.Encrypt(secret, adapter1.PublicKeyHex);

        var act = () => adapter2.Decrypt(encrypted);
        act.Should().Throw<Exception>();
    }
}
