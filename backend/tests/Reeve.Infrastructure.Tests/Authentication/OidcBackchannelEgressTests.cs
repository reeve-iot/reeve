using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.OAuth;
using Reeve.Infrastructure.Tests.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcBackchannelEgressTests
{
    private const string IdpHost = "idp.example";

    private static (IOidcBackchannelClient Client, PluginOAuthEgressTests.RecordingRecorder Recorder, ServiceProvider Provider) Build(
        Func<IPAddress> resolve, bool allowPrivateMetadata, TestAllowlist? allowlist = null)
    {
        var recorder = new PluginOAuthEgressTests.RecordingRecorder();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Oidc:AllowInsecureMetadata"] = "true",
            [OidcBackchannelClient.AllowPrivateMetadataKey] = allowPrivateMetadata ? "true" : "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Options.Create(new SsrfGuardOptions()));
        services.AddSingleton(new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist ?? new TestAllowlist()))
        {
            ResolveHost = (_, _) => Task.FromResult(new[] { resolve() }),
        });
        services.AddSingleton<IBlockedEgressRecorder>(recorder);
        services.AddSingleton(new OidcSigningKeyRefetchGate(TimeProvider.System));
        services.AddOidcBackchannelClient();
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IOidcBackchannelClient>(), recorder, provider);
    }

    private static OidcRefreshRequest Refresh(int port) => new(
        ProviderName: "idp", Issuer: $"http://{IdpHost}:{port}", MetadataAddress: $"http://{IdpHost}:{port}/.well-known/openid-configuration",
        TokenEndpoint: $"http://{IdpHost}:{port}/token", ClientId: "reeve", ClientSecret: "secret", RefreshToken: "refresh");

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("169.254.169.254", true)]
    [InlineData("fd00:ec2::254", true)]
    [InlineData("100.64.0.1", true)]
    public async Task A_token_endpoint_resolving_to_a_closed_address_is_refused_at_connect_and_recorded(
        string address, bool allowPrivateMetadata)
    {
        var (client, recorder, provider) = Build(() => IPAddress.Parse(address), allowPrivateMetadata);
        await using var _ = provider;

        var refresh = () => client.RefreshTokensAsync(Refresh(443));

        (await refresh.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
            .Which.ResolvedIp.Should().Be(IPAddress.Parse(address));
        recorder.Signals.Should().ContainSingle().Which.Subsystem.Should().Be("core:oidc");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task A_token_endpoint_on_a_private_address_is_reached_when_private_metadata_is_allowed_or_the_address_or_host_is_listed(
        bool allowPrivateMetadata, bool addressListed, bool hostListed)
    {
        using var server = new LoopbackHttpResponder("""{"id_token":"t","refresh_token":"r2","expires_in":60}""");
        var allowlist = new TestAllowlist();
        if (addressListed) allowlist.AllowedAddresses.Add(IPAddress.Loopback);
        if (hostListed) allowlist.AllowedPrivateHosts.Add(IdpHost);
        var (client, recorder, provider) = Build(() => IPAddress.Loopback, allowPrivateMetadata, allowlist);
        await using var _ = provider;

        var answer = await client.RefreshTokensAsync(Refresh(server.Port));

        answer.RefreshToken.Should().Be("r2");
        recorder.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_name_that_rebinds_to_a_private_address_after_an_admitted_answer_is_refused_at_the_next_connect()
    {
        using var server = new LoopbackHttpResponder("""{"id_token":"t","expires_in":60}""");
        var answers = new Queue<IPAddress>([IPAddress.Loopback, IPAddress.Parse("10.0.0.5")]);
        var (client, recorder, provider) = Build(() => answers.Dequeue(), allowPrivateMetadata: false,
            new TestAllowlist { AllowedAddresses = { IPAddress.Loopback } });
        await using var _ = provider;

        await client.RefreshTokensAsync(Refresh(server.Port));
        var second = () => client.RefreshTokensAsync(Refresh(server.Port));

        (await second.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
            .Which.ResolvedIp.Should().Be(IPAddress.Parse("10.0.0.5"));
        recorder.Signals.Should().ContainSingle();
    }
}
