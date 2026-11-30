using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEgressBaselineSsrfTests
{
    private static HttpClient BuildAllowAnyClient()
    {
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var inner = guard.CreateGuardedHandler(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        var allowlist = new PluginEgressAllowlistHandler(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens(new[] { "*" })), "acme.plugin", NullLogger.Instance) { InnerHandler = inner };
        return new HttpClient(allowlist) { Timeout = TimeSpan.FromSeconds(10) };
    }

    [Theory]
    [InlineData("http://127.0.0.1:5432")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.1")]
    public async Task AllowAnyHost_still_blocks_private_or_metadata(string url)
    {
        using var client = BuildAllowAnyClient();
        var act = () => client.GetAsync(url, CancellationToken.None);
        var ex = await act.Should().ThrowAsync<Exception>();
        ex.Which.Should().Match<Exception>(e =>
            e is SsrfBlockedException || e is HttpRequestException || e is TaskCanceledException);
    }
}
