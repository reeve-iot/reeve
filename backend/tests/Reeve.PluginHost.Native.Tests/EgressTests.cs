using AwesomeAssertions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class EgressTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Pem = "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n";

    private static readonly PoolEgressSettings OfTheReplica = new(string.Empty, 0, "user", "secret", 5000, 1024);

    [Fact]
    public async Task The_proxy_is_the_one_of_the_settings()
    {
        await using var plugin = await StartedAsync(OfTheReplica with { ProxyHost = "proxy.example", ProxyPort = 1080 });

        var answer = await plugin.HostAsync("egress.proxy");

        answer!.Body.Should().Be("""{"connectTimeoutMs":5000,"host":"proxy.example","maxResponseBytes":1024,"password":"secret","port":1080,"username":"user"}""");
    }

    [Fact]
    public async Task The_proxy_follows_the_replica_that_lives()
    {
        await using var plugin = await StartNativeAsync();
        plugin.Facades = [HostFacades.HttpEgress];
        plugin.Egress = OfTheReplica;
        await plugin.StartAsync();

        (await plugin.HostAsync("egress.proxy"))!.Body.Should().StartWith("FAILED: No backend replica with an egress proxy is reachable");
        plugin.Host.Live = [new HostReplica("replica-b", "1", "second.example:1081")];

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!(await plugin.HostAsync("egress.proxy"))!.Body!.Contains("\"host\":\"second.example\"", StringComparison.Ordinal))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), limit.Token);
        }
    }

    [Fact]
    public async Task The_authorities_of_the_home_are_given_as_they_are_now()
    {
        await using var plugin = await StartedAsync(null);
        plugin.Host.Answer(EgressTargets.TlsRoots, _ => new { certificatesPem = string.Empty });
        (await plugin.HostAsync("tls.trust"))!.Body.Should().Be("""{"certificatesPem":""}""");

        plugin.Host.Answer(EgressTargets.TlsRoots, _ => new { certificatesPem = Pem });
        (await plugin.HostAsync("tls.trust"))!.Body.Should().Contain("BEGIN CERTIFICATE");

        plugin.Host.Answer(EgressTargets.TlsRoots, _ => throw new PoolCallException(HostFaultCodes.InvalidOperation, "The list cannot be read."));
        (await plugin.HostAsync("tls.trust"))!.Body.Should().Be("INVALID_OPERATION: The list cannot be read.");
    }

    [Fact]
    public async Task What_the_plugin_says_about_certificates_reaches_the_host()
    {
        await using var plugin = await StartedAsync(OfTheReplica);

        await plugin.HostAsync("tls.accepted", """{"host":"good.example","port":443}""");
        await plugin.HostAsync("tls.rejected", """{"host":"bad.example","port":8443,"problems":["NameMismatch","ChainErrors"],"issuer":"CN=Unknown","chainStatus":["UntrustedRoot"],"subject":"CN=bad","notBefore":"1970-01-01T00:00:00+00:00","thumbprintSha256":"AB"}""");
        await plugin.HostAsync("tls.rejected", """{"host":"none.example","port":443,"problems":["NotAvailable"],"issuer":"unknown"}""");

        await plugin.WaitForAsync("good.example");
        await plugin.WaitForAsync("bad.example");
        await plugin.WaitForAsync("none.example");
        plugin.Lines.Should().Contain(line => line.StartsWith($"host {EgressTargets.TlsAccepted}") && line.Contains("good.example"))
            .And.Contain(line => line.StartsWith($"host {EgressTargets.TlsRejected}") && line.Contains("\"policyErrors\":6") && line.Contains("UntrustedRoot") && line.Contains("CN=bad"))
            .And.Contain(line => line.Contains("none.example") && line.Contains("\"policyErrors\":1"));
    }

    private async Task<NativeSide> StartedAsync(PoolEgressSettings? settings)
    {
        var plugin = await StartNativeAsync();
        plugin.Facades = settings is null ? [HostFacades.TlsTrust] : [HostFacades.HttpEgress];
        plugin.Egress = settings;
        await plugin.StartAsync();
        return plugin;
    }
}
