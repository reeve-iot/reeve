using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Reeve.Api.Telemetry;
using Reeve.Egress;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;

namespace Reeve.Api.Tests.Telemetry;

public sealed class HttpClientTraceRedactionTests
{
    private const string Token = "Zq9-webhookSecret_AbCdEf0123456789xyzTOKEN";

    [Fact]
    public async Task A_plugin_call_span_carries_the_host_but_not_the_token()
    {
        var span = await TraceOneCallAsync(inner => new LoggingHttpHandler(new NoopSink(), HttpCallPathPolicy.Redacted)
            { InnerHandler = inner });

        var url = span.GetTagItem("url.full") as string;
        url.Should().StartWith("http://127.0.0.1:");
        url.Should().NotContain(Token);
        span.TagObjects.Select(t => t.Value?.ToString() ?? string.Empty).Should().NotContain(v => v.Contains(Token));
    }

    [Fact]
    public async Task A_workflow_call_keeps_its_path_in_the_run_log_but_not_on_the_span()
    {
        var sink = new CapturingSink();
        var span = await TraceOneCallAsync(inner => new LoggingHttpHandler(sink, HttpCallPathPolicy.Verbatim)
            { InnerHandler = inner });

        sink.Paths.Should().ContainSingle().Which.Should().Be($"/api/webhooks/1/{Token}");
        (span.GetTagItem("url.full") as string).Should().NotContain(Token);
    }

    [Fact]
    public async Task A_workflow_redirect_hop_below_the_logging_handler_keeps_the_token_off_its_span()
    {
        var spans = await TraceCallsAsync(
            inner => new LoggingHttpHandler(new NoopSink(), HttpCallPathPolicy.Verbatim)
                { InnerHandler = new SafeRedirectHandler { InnerHandler = inner } },
            path: "/start",
            $"HTTP/1.1 302 Found\r\nLocation: /files/{Token}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            NoContent);

        spans.Should().HaveCount(2);
        spans.Select(s => s.GetTagItem("url.full") as string).Should().NotContain(url => url!.Contains(Token));
    }

    [Fact]
    public async Task A_call_outside_the_logging_handler_keeps_its_path_on_the_span()
    {
        var span = await TraceOneCallAsync(inner => inner);

        (span.GetTagItem("url.full") as string).Should().EndWith($"/api/webhooks/1/{Token}");
    }

    private const string NoContent = "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";

    private static async Task<Activity> TraceOneCallAsync(Func<HttpMessageHandler, HttpMessageHandler> chain)
    {
        var spans = await TraceCallsAsync(chain, $"/api/webhooks/1/{Token}", NoContent);
        return spans.Should().ContainSingle().Subject;
    }

    private static async Task<List<Activity>> TraceCallsAsync(
        Func<HttpMessageHandler, HttpMessageHandler> chain, string path, params string[] responses)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = AnswerAsync(listener, responses);

        var spans = new List<Activity>();
        using (Sdk.CreateTracerProviderBuilder()
                   .AddHttpClientInstrumentation(ReeveHttpClientTracing.Configure)
                   .AddProcessor(new CollectingProcessor(spans, port))
                   .Build())
        {
            using var client = new HttpClient(chain(new SocketsHttpHandler { AllowAutoRedirect = false }));
            using var response = await client.GetAsync($"http://127.0.0.1:{port}{path}");
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        await server;
        listener.Stop();
        lock (spans) return spans.ToList();
    }

    private static async Task AnswerAsync(TcpListener listener, string[] responses)
    {
        foreach (var answer in responses)
        {
            using var socket = await listener.AcceptSocketAsync();
            var buffer = new byte[8192];
            var received = new StringBuilder();
            while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                if (read == 0) break;
                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
            await socket.SendAsync(Encoding.ASCII.GetBytes(answer), SocketFlags.None);
        }
    }

    private sealed class CollectingProcessor(List<Activity> spans, int port) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            if (data.GetTagItem("server.port") is int p && p == port)
                lock (spans) spans.Add(data);
        }
    }

    private sealed class NoopSink : IHttpCallSink
    {
        public void Record(HttpCallRecord call) { }
    }

    private sealed class CapturingSink : IHttpCallSink
    {
        public List<string> Paths { get; } = [];
        public void Record(HttpCallRecord call) => Paths.Add(call.Path);
    }
}
