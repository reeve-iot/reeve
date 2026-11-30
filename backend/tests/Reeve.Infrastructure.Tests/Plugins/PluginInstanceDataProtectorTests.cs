using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using System.Text;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceDataProtectorTests
{
    private static IDataProtectionProvider Provider() => new EphemeralDataProtectionProvider();

    [Fact]
    public void Protect_then_Unprotect_round_trips_for_same_instance()
    {
        var instanceId = Guid.NewGuid();
        var knownSecrets = new Reeve.Infrastructure.Observability.KnownSecretRegistry();
        var sut = new PluginInstanceDataProtector(Provider(), "acme.thermostat", instanceId, knownSecrets);

        var secret = Encoding.UTF8.GetBytes("refresh-token-xyz");
        var sealed_ = sut.Protect(secret);

        sealed_.Should().NotEqual(secret, "protected bytes must not equal the plaintext");
        sut.Unprotect(sealed_).Should().Equal(secret);
        knownSecrets.Mask("refresh-token-xyz").Should().Be("***");
    }

    [Fact]
    public void A_different_instance_cannot_unprotect_another_instances_blob()
    {
        var provider = Provider();
        var a = new PluginInstanceDataProtector(provider, "acme.thermostat", Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var b = new PluginInstanceDataProtector(provider, "acme.thermostat", Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var blob = a.Protect(Encoding.UTF8.GetBytes("a-secret"));

        var act = () => b.Unprotect(blob);
        act.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Fact]
    public void A_different_plugin_type_cannot_unprotect()
    {
        var provider = Provider();
        var instanceId = Guid.NewGuid();
        var a = new PluginInstanceDataProtector(provider, "acme.thermostat", instanceId, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var b = new PluginInstanceDataProtector(provider, "evil.exfil", instanceId, new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var blob = a.Protect(Encoding.UTF8.GetBytes("a-secret"));

        var act = () => b.Unprotect(blob);
        act.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Fact]
    public void Construction_with_empty_instance_id_throws()
    {
        var act = () => new PluginInstanceDataProtector(Provider(), "acme.thermostat", Guid.Empty, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        act.Should().Throw<ArgumentException>().WithParameterName("instanceId");
    }

    [Fact]
    public void Construction_with_blank_plugin_type_throws()
    {
        var act = () => new PluginInstanceDataProtector(Provider(), "  ", Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        act.Should().Throw<ArgumentException>().WithParameterName("pluginTypeId");
    }
}
