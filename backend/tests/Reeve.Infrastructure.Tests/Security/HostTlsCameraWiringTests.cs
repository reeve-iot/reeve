using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class HostTlsCameraWiringTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_camera_origin_is_reached_only_when_its_ca_is_listed(bool askToClose)
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        await using var listed = CameraServices(ca);
        await using var empty = CameraServices(null);
        var headers = askToClose ? new Dictionary<string, string> { ["Connection"] = "close" } : null;
        var uri = new Uri($"https://localhost:{server.Port}/snapshot");

        using (var answer = await listed.GetRequiredService<CameraProxyClient>().OpenAsync(uri, headers, TestContext.Current.CancellationToken))
        {
        }

        var refused = () => empty.GetRequiredService<CameraProxyClient>().OpenAsync(uri, headers, TestContext.Current.CancellationToken);

        await refused.Should().ThrowAsync<CameraUpstreamUnavailableException>();
        server.Requests.Should().Be(1);
    }

    private static ServiceProvider CameraServices(TestCa? listed)
    {
        var values = new Dictionary<string, string?>();
        if (listed is not null)
        {
            values["Tls:TrustedCaCertificates"] = listed.Pem;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHostTlsTrust(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddCameraProxyClient();
        return services.BuildServiceProvider();
    }
}
