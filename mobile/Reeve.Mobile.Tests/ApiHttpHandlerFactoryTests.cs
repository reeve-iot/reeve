using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ApiHttpHandlerFactoryTests
{
    private const string Json = "[{\"id\":\"94bfb30e-0749-4c35-a56a-f6cd6b792957\",\"friendlyName\":\"Bathroom Climate Sensor\"}]";

    [Theory]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task Compressed_json_is_decoded_and_both_encodings_are_offered(string encoding)
    {
        await using var server = await OneShotServer.StartAsync(encoding, Encode(Json, encoding));
        using var client = new HttpClient(ApiHttpHandlerFactory.Create(new CookieContainer()));

        var body = await client.GetStringAsync(server.Url);

        body.Should().Be(Json);
        var acceptEncoding = await server.RequestHeaderAsync("Accept-Encoding");
        acceptEncoding.Should().Contain("br").And.Contain("gzip");
    }

    [Fact]
    public async Task The_shared_cookie_jar_rides_on_every_request()
    {
        await using var server = await OneShotServer.StartAsync(contentEncoding: null, Encoding.UTF8.GetBytes(Json));
        var cookies = new CookieContainer();
        cookies.Add(server.Url, new Cookie("rv_session", "abc"));
        using var client = new HttpClient(ApiHttpHandlerFactory.Create(cookies));

        await client.GetStringAsync(server.Url);

        (await server.RequestHeaderAsync("Cookie")).Should().Contain("rv_session=abc");
    }

    private static byte[] Encode(string text, string encoding)
    {
        using var output = new MemoryStream();
        using (Stream encoder = encoding == "br"
                   ? new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true)
                   : new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            encoder.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
    }

    private sealed class OneShotServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly Task<Dictionary<string, string>> served;

        private OneShotServer(TcpListener listener, string? contentEncoding, byte[] body)
        {
            this.listener = listener;
            Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/devices");
            served = ServeAsync(contentEncoding, body);
        }

        public Uri Url { get; }

        public static Task<OneShotServer> StartAsync(string? contentEncoding, byte[] body)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new OneShotServer(listener, contentEncoding, body));
        }

        public async Task<string> RequestHeaderAsync(string name)
        {
            var headers = await served.WaitAsync(TimeSpan.FromSeconds(10));
            return headers.TryGetValue(name, out var value) ? value : string.Empty;
        }

        private async Task<Dictionary<string, string>> ServeAsync(string? contentEncoding, byte[] body)
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await reader.ReadLineAsync();
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
            {
                var colon = line.IndexOf(':');
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }

            var head = new StringBuilder()
                .Append("HTTP/1.1 200 OK\r\n")
                .Append("Content-Type: application/json\r\n")
                .Append(contentEncoding is null ? string.Empty : $"Content-Encoding: {contentEncoding}\r\n")
                .Append($"Content-Length: {body.Length}\r\n")
                .Append("Connection: close\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
            await stream.WriteAsync(body);
            await stream.FlushAsync();
            return headers;
        }

        public async ValueTask DisposeAsync()
        {
            listener.Stop();
            try
            {
                await served.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception)
            {
            }
        }
    }
}
