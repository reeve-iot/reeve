using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class S3HintMismatchThroughSdkTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource stop = new();
    private TcpListener listener = null!;
    private Task serving = Task.CompletedTask;
    private S3ObjectStorageBackend backend = null!;

    public ValueTask InitializeAsync()
    {
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        serving = ServeAsync();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        backend = new S3ObjectStorageBackend(
            new S3BackendConfigReader(new S3ConnectionConfig(
                Endpoint: $"http://127.0.0.1:{port}", Region: "us-east-1", Bucket: "bucket", AccessKey: "ak", SecretKey: "sk", Prefix: "reeve", ForcePathStyle: true)),
            new ObjectStorageEncryptor(new EphemeralDataProtectionProvider()),
            BackendCapReader.CreateForTests(),
            NullLogger<S3ObjectStorageBackend>.Instance,
            new DefaultS3ClientFactory(HostTlsTrust.None));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        backend.Dispose();
        await stop.CancelAsync();
        listener.Stop();
        await serving.WaitAsync(Guard);
        stop.Dispose();
    }

    [Fact]
    public async Task A_source_shorter_than_its_hint_reaches_the_caller_as_an_argument_exception()
    {
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes("short"), writable: false);

        var write = async () => await backend.WriteAsync("pooled", "blob/short", source, 50, sensitive: false, CancellationToken.None).WaitAsync(Guard);

        (await write.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("before its size hint of 50");
    }

    [Fact]
    public async Task A_source_longer_than_its_hint_reaches_the_caller_as_an_argument_exception()
    {
        await using var source = new MemoryStream(new byte[200], writable: false);

        var write = async () => await backend.WriteAsync("pooled", "blob/long", source, 50, sensitive: false, CancellationToken.None).WaitAsync(Guard);

        (await write.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("exceeds its size hint of 50");
    }

    private async Task ServeAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                connections.Add(ServeConnectionAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        await Task.WhenAll(connections);
    }

    private async Task ServeConnectionAsync(TcpClient client)
    {
        using var owned = client;
        var stream = client.GetStream();
        var buffer = new byte[16384];
        var head = new StringBuilder();
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, stop.Token);
                if (read == 0)
                {
                    return;
                }

                head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                var text = head.ToString();
                if (!text.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    continue;
                }

                head.Clear();
                if (text.StartsWith("HEAD ", StringComparison.Ordinal))
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n"), stop.Token);
                    continue;
                }

                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), stop.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }
}
