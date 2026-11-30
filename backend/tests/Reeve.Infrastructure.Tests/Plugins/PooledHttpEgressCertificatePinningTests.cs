using System.Net.Http;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PooledHttpEgressCertificatePinningTests
{
    [Fact]
    public void CreateHttpClient_with_pins_builds_a_pin_aware_handler()
    {
        IReadOnlyDictionary<string, PluginTrustedCertificate>? seen = null;
        var calls = 0;
        HttpMessageHandler Factory(IReadOnlyDictionary<string, PluginTrustedCertificate> pins)
        {
            seen = pins;
            calls++;
            return new SocketsHttpHandler();
        }

        var egress = new PooledHttpEgress(
            PluginEgressScope.DenyAll, "p.type", NullLogger.Instance,
            Substitute.For<IHttpCallSink>(), new SocketsHttpHandler(), Factory,
            new PluginEgressOptions().MaxResponseContentBufferBytes);

        var pins = new Dictionary<string, PluginTrustedCertificate>
        {
            ["bridge.local"] = new() { Sha256Thumbprints = ["ABCD"] },
        };

        using var client = egress.CreateHttpClient(new PluginHttpClientOptions { TrustedCertificates = pins });

        calls.Should().Be(1, "a pin-aware handler is built when the caller pins a host");
        seen.Should().BeSameAs(pins);
    }

    [Fact]
    public void CreateHttpClient_without_pins_reuses_the_shared_handler()
    {
        var calls = 0;
        HttpMessageHandler Factory(IReadOnlyDictionary<string, PluginTrustedCertificate> pins)
        {
            calls++;
            return new SocketsHttpHandler();
        }

        var egress = new PooledHttpEgress(
            PluginEgressScope.DenyAll, "p.type", NullLogger.Instance,
            Substitute.For<IHttpCallSink>(), new SocketsHttpHandler(), Factory,
            new PluginEgressOptions().MaxResponseContentBufferBytes);

        using var client = egress.CreateHttpClient(new PluginHttpClientOptions());

        calls.Should().Be(0, "the common no-pin path stays on the single shared guarded handler");
    }
}
