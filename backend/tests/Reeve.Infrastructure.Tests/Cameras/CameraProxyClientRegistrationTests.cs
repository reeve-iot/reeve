using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraProxyClientRegistrationTests
{
    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCameraProxyClient();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider Provider(TimeSpan connectTimeout)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCameraProxyClient(connectTimeout);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_client_imposes_no_overall_timeout()
    {
        using var provider = Provider();

        provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(nameof(CameraProxyClient))
            .Timeout.Should().Be(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public async Task The_connect_timeout_bounds_a_workload_that_is_not_there()
    {
        using var provider = Provider(connectTimeout: TimeSpan.FromMilliseconds(100));
        var client = provider.GetRequiredService<CameraProxyClient>();
        var stopwatch = Stopwatch.StartNew();

        var act = async () => await client.OpenAsync(new Uri("http://192.0.2.1:1984/x"), null, CancellationToken.None);

        await act.Should().ThrowAsync<CameraUpstreamUnavailableException>();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Does_not_follow_a_redirect_the_workload_answers_with()
    {
        using var workload = new RedirectingWorkload();
        using var provider = Provider();

        using var opened = await provider.GetRequiredService<CameraProxyClient>()
            .OpenAsync(workload.Uri, null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        opened.StatusCode.Should().Be(HttpStatusCode.Redirect);
        workload.ElsewhereWasDialled.Should().BeFalse("the redirect target is outside the checked origin");
    }

    private sealed class RedirectingWorkload : IDisposable
    {
        private readonly TcpListener camera;
        private readonly TcpListener elsewhere;
        private volatile bool dialled;

        public RedirectingWorkload()
        {
            elsewhere = new TcpListener(IPAddress.Loopback, 0);
            elsewhere.Start();
            var elsewhereUri = $"http://127.0.0.1:{((IPEndPoint)elsewhere.LocalEndpoint).Port}/latest/meta-data/";

            camera = new TcpListener(IPAddress.Loopback, 0);
            camera.Start();
            Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)camera.LocalEndpoint).Port}/api/frame.jpeg");

            _ = Task.Run(() => ServeAsync(camera, $"HTTP/1.1 302 Found\r\nLocation: {elsewhereUri}\r\nContent-Length: 0\r\n\r\n", null));
            _ = Task.Run(() => ServeAsync(elsewhere, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nsecret", () => dialled = true));
        }

        public Uri Uri { get; }

        public bool ElsewhereWasDialled => dialled;

        private static async Task ServeAsync(TcpListener listener, string response, Action? onRequest)
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    await HttpRequestHead.ReadAsync(stream);
                    onRequest?.Invoke();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    await stream.FlushAsync();
                }
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            camera.Dispose();
            elsewhere.Dispose();
        }
    }
}
