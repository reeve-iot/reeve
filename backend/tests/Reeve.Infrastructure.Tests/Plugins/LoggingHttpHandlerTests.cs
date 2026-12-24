using System.Net;
using AwesomeAssertions;
using Reeve.Egress;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class LoggingHttpHandlerTests
{
    private sealed class CapturingSink : IHttpCallSink
    {
        public readonly List<HttpCallRecord> Records = new();
        public void Record(HttpCallRecord call) => Records.Add(call);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(responder(request));
    }

    private sealed class UnansweringHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The delay ended without a cancellation.");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unanswered_call_is_recorded_only_when_asked_for(bool recordUnanswered)
    {
        var sink = new CapturingSink();
        var inner = new UnansweringHandler();
        var client = new HttpClient(new LoggingHttpHandler(sink, HttpCallPathPolicy.Verbatim, recordUnanswered) { InnerHandler = inner });
        using var cancel = new CancellationTokenSource();

        var sent = client.GetAsync("https://slow.example.com/ping?secret=1", cancel.Token);
        await inner.Entered.Task;
        await cancel.CancelAsync();

        await ((Func<Task>)(() => sent)).Should().ThrowAsync<OperationCanceledException>();
        if (!recordUnanswered)
        {
            sink.Records.Should().BeEmpty();
            return;
        }

        var r = sink.Records.Should().ContainSingle().Subject;
        r.StatusCode.Should().BeNull();
        r.Error.Should().Be(LoggingHttpHandler.NoResponseError);
        r.Path.Should().Be("/ping");
    }

    private static HttpClient BuildClient(IHttpCallSink sink, HttpMessageHandler inner)
        => new(new LoggingHttpHandler(sink, HttpCallPathPolicy.Verbatim) { InnerHandler = inner });

    [Fact]
    public async Task Records_method_host_path_and_status_for_successful_call()
    {
        var sink = new CapturingSink();
        var client = BuildClient(sink, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)));
        await client.PostAsync("https://api.example.com/v1/items", new StringContent("{}"));
        var r = sink.Records.Should().ContainSingle().Subject;
        r.Method.Should().Be("POST");
        r.Host.Should().Be("api.example.com");
        r.Path.Should().Be("/v1/items");
        r.StatusCode.Should().Be(201);
        r.Error.Should().BeNull();
        r.DurationMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Strips_query_string_from_recorded_path()
    {
        var sink = new CapturingSink();
        var client = BuildClient(sink, new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        await client.GetAsync("https://example.com/data?api_key=leak-me&page=2");
        var r = sink.Records[0];
        r.Path.Should().Be("/data");
        r.Path.Should().NotContain("leak-me").And.NotContain("api_key");
    }

    [Fact]
    public async Task Records_null_status_and_error_type_when_call_faults_then_rethrows()
    {
        var sink = new CapturingSink();
        var client = BuildClient(sink, new StubHandler(_ => throw new HttpRequestException("refused")));
        await ((Func<Task>)(() => client.GetAsync("https://down.example.com/ping"))).Should().ThrowAsync<HttpRequestException>();
        var r = sink.Records.Should().ContainSingle().Subject;
        r.StatusCode.Should().BeNull();
        r.Error.Should().Be(nameof(HttpRequestException));
        r.Host.Should().Be("down.example.com");
    }
}
