using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Controllers;
using Reeve.Api.Tests.Http;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Api.Tests.Controllers;

public sealed class CameraStreamResultTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    private static CameraUpstreamResponse Upstream(HttpContent content, HttpStatusCode status = HttpStatusCode.OK)
        => new(new HttpResponseMessage(status) { Content = content });

    private static HttpContent Jpeg(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("image/jpeg");
        return content;
    }

    private static (ActionContext Context, MemoryStream Body) Context(CancellationToken cancellationToken = default)
    {
        var httpContext = new DefaultHttpContext { RequestAborted = cancellationToken, RequestServices = Services };
        var body = new MemoryStream();
        httpContext.Response.Body = body;
        return (new ActionContext(httpContext, new RouteData(), new ActionDescriptor()), body);
    }

    [Fact]
    public async Task Writes_the_upstream_status_content_type_and_bytes_through()
    {
        var (context, body) = Context();

        await new CameraStreamResult(Upstream(Jpeg([1, 2, 3])), CameraMediaKind.Image).ExecuteResultAsync(context);

        context.HttpContext.Response.StatusCode.Should().Be(200);
        context.HttpContext.Response.ContentType.Should().Be("image/jpeg");
        body.ToArray().Should().Equal(1, 2, 3);
    }

    [Theory]
    [InlineData("text/html", false)]
    [InlineData("text/html; charset=utf-8", true)]
    [InlineData("application/javascript", false)]
    [InlineData("text/javascript", true)]
    [InlineData("image/svg+xml", false)]
    [InlineData("application/xhtml+xml", false)]
    [InlineData("video/mp4", false)]
    [InlineData("image/jpeg", true)]
    [InlineData("not a media type", false)]
    public async Task An_upstream_type_the_route_does_not_serve_goes_out_as_opaque_bytes(string upstreamType, bool video)
    {
        var (context, body) = Context();
        var content = new StringContent("<script src=\"/api/devices/x/camera/events/b/snapshot.jpg\"></script>");
        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", upstreamType);

        await new CameraStreamResult(Upstream(content), video ? CameraMediaKind.Video : CameraMediaKind.Image).ExecuteResultAsync(context);

        context.HttpContext.Response.StatusCode.Should().Be(200);
        context.HttpContext.Response.ContentType.Should().Be("application/octet-stream");
        body.Length.Should().BeGreaterThan(0, "the bytes still reach the viewer; only their type is not the upstream's to choose");
    }

    [Theory]
    [InlineData("image/jpeg", false, "image/jpeg")]
    [InlineData("IMAGE/PNG", false, "image/png")]
    [InlineData("video/mp4; codecs=\"avc1.640028\"", true, "video/mp4")]
    public async Task A_media_type_the_route_serves_is_passed_on_without_its_parameters(string upstreamType, bool video, string expected)
    {
        var (context, _) = Context();
        var content = new ByteArrayContent([1]);
        content.Headers.TryAddWithoutValidation("Content-Type", upstreamType);

        await new CameraStreamResult(Upstream(content), video ? CameraMediaKind.Video : CameraMediaKind.Image).ExecuteResultAsync(context);

        context.HttpContext.Response.ContentType.Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_response_is_a_sandboxed_document_that_runs_no_script(bool video)
    {
        var (context, _) = Context();

        await new CameraStreamResult(Upstream(Jpeg([1])), video ? CameraMediaKind.Video : CameraMediaKind.Image)
            .ExecuteResultAsync(context);

        var policy = context.HttpContext.Response.Headers.ContentSecurityPolicy.ToString();
        policy.Should().StartWith("sandbox").And.Contain("default-src 'none'")
            .And.NotContain("script-src").And.NotContain("allow-scripts");
        context.HttpContext.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
    }

    [Fact]
    public async Task Tells_the_browser_not_to_store_the_picture()
    {
        var (context, _) = Context();

        await new CameraStreamResult(Upstream(Jpeg([1, 2, 3])), CameraMediaKind.Image).ExecuteResultAsync(context);

        context.HttpContext.Response.Headers.CacheControl.ToString().Should().Contain("no-store");
        context.HttpContext.Response.Headers.Pragma.ToString().Should().Contain("no-cache");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 502)]
    [InlineData(HttpStatusCode.Unauthorized, 502)]
    [InlineData(HttpStatusCode.Forbidden, 502)]
    [InlineData(HttpStatusCode.TooManyRequests, 502)]
    [InlineData(HttpStatusCode.Redirect, 502)]
    [InlineData(HttpStatusCode.InternalServerError, 503)]
    [InlineData(HttpStatusCode.BadGateway, 503)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 503)]
    public async Task Answers_an_upstream_failure_in_our_own_vocabulary(HttpStatusCode upstream, int expected)
    {
        var (context, _) = Context();

        await new CameraStreamResult(Upstream(Jpeg([]), upstream), CameraMediaKind.Image).ExecuteResultAsync(context);

        context.HttpContext.Response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task Keeps_the_upstreams_own_body_away_from_the_client()
    {
        var (context, body) = Context();
        var content = new StringContent("streams: not found: cam-1\n  at go2rtc/streams.go:118");
        content.Headers.ContentType = new("text/plain");

        await new CameraStreamResult(Upstream(content, HttpStatusCode.NotFound), CameraMediaKind.Image).ExecuteResultAsync(context);

        var written = System.Text.Encoding.UTF8.GetString(body.ToArray());
        written.Should().NotContain("go2rtc").And.NotContain("cam-1");
        context.HttpContext.Response.ContentType.Should().Contain("problem+json");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NoContent, false)]
    [InlineData(HttpStatusCode.ResetContent, true)]
    [InlineData(HttpStatusCode.PartialContent, true)]
    public async Task An_empty_picture_answers_that_the_camera_is_unavailable(HttpStatusCode upstream, bool video)
    {
        var (context, body) = Context();
        context.HttpContext.Request.Path = "/api/camera-media/probe";
        var incomplete = 0;

        await new CameraStreamResult(
                Upstream(Jpeg([]), upstream),
                video ? CameraMediaKind.Video : CameraMediaKind.Image,
                onIncomplete: () => incomplete++)
            .ExecuteResultAsync(context);

        var response = context.HttpContext.Response;
        response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        response.ContentType.Should().Be("application/problem+json");
        response.Headers.ContentSecurityPolicy.Should().BeEmpty();
        response.Headers.XContentTypeOptions.Should().BeEmpty();
        response.Headers.CacheControl.ToString().Should().Contain("no-store");
        var problem = JsonDocument.Parse(body.ToArray()).RootElement;
        problem.GetProperty("detail").GetString().Should().Be("The camera is not available right now");
        problem.GetProperty("instance").GetString().Should().Be("/api/camera-media/probe");
        problem.GetProperty("traceId").GetString().Should().Be(context.HttpContext.TraceIdentifier).And.NotBeNullOrEmpty();
        incomplete.Should().Be(1);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(300_000, 7)]
    [InlineData(300_000, 300_000)]
    public async Task A_picture_that_arrives_in_pieces_is_passed_on_byte_for_byte(int length, int piece)
    {
        var (context, body) = Context();
        var picture = Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray();
        var incomplete = 0;

        await new CameraStreamResult(
                Upstream(new StreamContent(new PiecewiseStream(picture, piece))),
                CameraMediaKind.Image,
                onIncomplete: () => incomplete++)
            .ExecuteResultAsync(context);

        context.HttpContext.Response.StatusCode.Should().Be(200);
        body.ToArray().Should().Equal(picture);
        incomplete.Should().Be(0);
    }

    [Fact]
    public async Task A_viewer_who_disconnects_mid_stream_is_not_an_error()
    {
        using var disconnect = new CancellationTokenSource();
        var (context, _) = Context(disconnect.Token);
        var upstream = Upstream(new StreamContent(new BlockingStream(disconnect)));

        var act = async () => await new CameraStreamResult(upstream, CameraMediaKind.Image)
            .ExecuteResultAsync(context);

        await act.Should().NotThrowAsync("a closed tab is not an error");
    }

    [Fact]
    public async Task Aborts_the_connection_when_a_started_body_is_cut_short()
    {
        var response = new ResponseCutRecorder { Started = true };
        var http = response.Context(Services);
        http.Response.Body = new MemoryStream();
        var upstream = Upstream(new StreamContent(new CutAfterFirstChunkStream()));

        await new CameraStreamResult(upstream, CameraMediaKind.Image)
            .ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));

        response.Aborted.Should().BeTrue();
    }

    [Fact]
    public async Task Does_not_abort_when_the_viewer_is_the_one_who_left()
    {
        using var disconnect = new CancellationTokenSource();
        var response = new ResponseCutRecorder { RequestAborted = disconnect.Token, Started = true };
        var http = response.Context(Services);
        http.Response.Body = new MemoryStream();
        var upstream = Upstream(new StreamContent(new BlockingStream(disconnect)));

        await new CameraStreamResult(upstream, CameraMediaKind.Image)
            .ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));

        response.Aborted.Should().BeFalse();
    }

    [Fact]
    public async Task A_picture_whose_deadline_passes_before_any_byte_answers_that_the_camera_is_unavailable()
    {
        var time = new FakeTimeProvider();
        var picture = new StallingPictureStream([]);
        var (context, body) = Context();
        var running = new CameraStreamResult(await OpenAsync(picture, time), CameraMediaKind.Image).ExecuteResultAsync(context);
        await picture.Stalled.WaitAsync(Patience);

        time.Advance(PictureDeadline);

        await running.WaitAsync(Patience);
        context.HttpContext.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.HttpContext.Response.ContentType.Should().Be("application/problem+json");
        JsonDocument.Parse(body.ToArray()).RootElement.GetProperty("detail").GetString()
            .Should().Be("The camera is not available right now");
    }

    [Fact]
    public async Task A_picture_cut_in_the_middle_by_its_deadline_is_aborted_not_finished()
    {
        var time = new FakeTimeProvider();
        var picture = new StallingPictureStream([1, 2, 3]);
        var response = new ResponseCutRecorder();
        var http = response.Context(Services);
        var written = new MemoryStream();
        http.Response.Body = written;
        var running = new CameraStreamResult(await OpenAsync(picture, time), CameraMediaKind.Image)
            .ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        await picture.Stalled.WaitAsync(Patience);
        response.Started = true;

        time.Advance(PictureDeadline);

        await running.WaitAsync(Patience);
        response.Aborted.Should().BeTrue();
        written.ToArray().Should().Equal(1, 2, 3);
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan PictureDeadline = TimeSpan.FromSeconds(5);

    private static Task<CameraUpstreamResponse> OpenAsync(Stream picture, TimeProvider time)
    {
        var content = new StreamContent(picture);
        content.Headers.ContentType = new("image/jpeg");
        return new CameraProxyClient(new HttpClient(new AnsweringHandler(content)), NullLogger<CameraProxyClient>.Instance, time)
            .OpenAsync(new Uri("http://wl:1984/api/frame.jpeg"), null, CancellationToken.None, PictureDeadline);
    }

    private sealed class StallingPictureStream(byte[] sent) : MemoryStream
    {
        private readonly TaskCompletionSource stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool served;

        public Task Stalled => stalled.Task;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!served && sent.Length > 0)
            {
                served = true;
                sent.CopyTo(buffer);
                return sent.Length;
            }

            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class AnsweringHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class PiecewiseStream(byte[] content, int piece) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(piece, buffer.Length)], cancellationToken);
    }

    private sealed class CutAfterFirstChunkStream : Stream
    {
        private bool served;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!served)
            {
                served = true;
                buffer.Span[0] = 7;
                return ValueTask.FromResult(1);
            }

            throw new OperationCanceledException("The deadline ran out.");
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingStream(CancellationTokenSource disconnect) : Stream
    {
        private bool served;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!served)
            {
                served = true;
                buffer.Span[0] = 42;
                return 1;
            }

            await disconnect.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
