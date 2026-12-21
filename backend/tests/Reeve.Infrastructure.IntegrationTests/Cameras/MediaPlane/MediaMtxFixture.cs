using System.Net;
using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.MediaPlane;

public sealed class MediaMtxFixture : IAsyncLifetime
{
    public const string PathName = "test";

    private const string Image = "bluenviron/mediamtx:1.21.4-ffmpeg";
    private const int WebRtcHttpPort = 8889;
    private const int ControlPort = 9997;

    public const string ControlUser = "reeve";
    public const string ControlPassword = "plane-password";

    private static readonly TimeSpan StartBudget = TimeSpan.FromMinutes(2.5);

    private const string Config =
        "webrtcAddress: :8889\n" +
        "api: yes\n" +
        "apiAddress: :9997\n" +
        "authInternalUsers:\n" +
        "  - user: any\n" +
        "    permissions:\n" +
        "      - action: publish\n" +
        "      - action: read\n" +
        "      - action: playback\n" +
        "  - user: " + ControlUser + "\n" +
        "    pass: " + ControlPassword + "\n" +
        "    permissions:\n" +
        "      - action: api\n" +
        "paths:\n" +
        "  test:\n" +
        "    runOnInit: ffmpeg -re -f lavfi -i testsrc=size=640x480:rate=15 -c:v libx264 -profile:v baseline" +
        " -preset ultrafast -tune zerolatency -pix_fmt yuv420p -g 30 -f rtsp rtsp://localhost:$RTSP_PORT/$MTX_PATH\n" +
        "    runOnInitRestart: yes\n";

    private readonly IContainer container = new ContainerBuilder(Image)
        .WithResourceMapping(Encoding.UTF8.GetBytes(Config), FilePath.Of("/mediamtx.yml"))
        .WithPortBinding(WebRtcHttpPort, assignRandomHostPort: true)
        .WithPortBinding(ControlPort, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(@"\[WebRTC\] started with listeners"))
        .Build();

    private string host = "127.0.0.1";

    public Uri SignallingAddress => new($"http://{host}:{container.GetMappedPublicPort(WebRtcHttpPort)}/");

    public Uri ControlAddress => new($"http://{host}:{container.GetMappedPublicPort(ControlPort)}/");

    public async ValueTask InitializeAsync()
    {
        using var budget = new CancellationTokenSource(StartBudget);
        try
        {
            await container.StartAsync(budget.Token);
            host = await ResolveReachableHostAsync(budget.Token);
        }
        catch (Exception failure)
        {
            throw new InvalidOperationException($"MediaMTX did not become reachable: {await LogsAsync()}", failure);
        }
    }

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    private async Task<string> LogsAsync()
    {
        try
        {
            var (stdout, stderr) = await container.GetLogsAsync();
            return stdout + stderr;
        }
        catch (Exception)
        {
            return "(no container logs)";
        }
    }

    private async Task<string> ResolveReachableHostAsync(CancellationToken cancellationToken)
    {
        var port = container.GetMappedPublicPort(WebRtcHttpPort);
        var candidates = new List<string> { "127.0.0.1", container.Hostname };
        if (DefaultGateway() is { } gateway)
        {
            candidates.Add(gateway);
        }

        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal))
        {
            try
            {
                using var client = new TcpClient();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(candidate, port, attempt.Token);
                return candidate;
            }
            catch (Exception failure) when (failure is SocketException or OperationCanceledException
                && !cancellationToken.IsCancellationRequested)
            {
            }
        }

        throw new InvalidOperationException(
            $"MediaMTX published {port} but none of [{string.Join(", ", candidates)}] accepted a connection");
    }

    private static string? DefaultGateway()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/net/route").Skip(1))
            {
                var columns = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length >= 3 && columns[1] == "00000000" && columns[2].Length == 8)
                {
                    return new IPAddress(Convert.ToUInt32(columns[2], 16)).ToString();
                }
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or FormatException)
        {
        }

        return null;
    }
}
