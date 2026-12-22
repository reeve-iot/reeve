using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public class SignalRDeviceHubConnectionFactoryTests
{
    [Fact]
    public async Task FirstRequestIsTheWebSocketUpgradeCarryingTheSessionCookie()
    {
        var (head, _) = await StartAgainstAsync("404 Not Found");

        head[0].Should().Be("GET /hubs/devices HTTP/1.1", "a negotiate would be a POST to /hubs/devices/negotiate");
        head.Should().Contain(line => line.Equals("Upgrade: websocket", StringComparison.OrdinalIgnoreCase));
        head.Should().Contain(line => line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)
            && line.Contains("reeve_session=session-value"), "the backend authenticates the hub by the session cookie");
    }

    [Theory]
    [InlineData("401 Unauthorized", true)]
    [InlineData("503 Service Unavailable", false)]
    public async Task OnlyA401AnswerIsReportedAsARefusedSession(string answer, bool refused)
    {
        var (_, error) = await StartAgainstAsync(answer);

        (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }).Should().Be(refused);
    }

    private static async Task<(string[] Head, Exception Error)> StartAgainstAsync(string answer)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var hubUrl = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/hubs/devices");
            var cookies = new CookieContainer();
            cookies.Add(hubUrl, new Cookie("reeve_session", "session-value"));
            await using var connection = new SignalRDeviceHubConnectionFactory().Create(hubUrl, cookies);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            var start = connection.StartAsync(timeout.Token);
            string[] head;
            using (var client = await listener.AcceptTcpClientAsync(timeout.Token))
            {
                head = await ReadRequestHeadAsync(client.GetStream(), timeout.Token);
                await client.GetStream().WriteAsync(
                    Encoding.ASCII.GetBytes($"HTTP/1.1 {answer}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
            }

            var error = await FluentActions.Awaiting(() => start).Should().ThrowAsync<Exception>();
            return (head, error.Which);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string[]> ReadRequestHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var received = new StringBuilder();
        var buffer = new byte[1024];
        while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return received.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    }
}
