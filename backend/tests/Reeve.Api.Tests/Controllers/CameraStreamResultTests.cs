using System.Net;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Controllers;
using Reeve.Api.Tests.Http;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Cameras;

namespace Reeve.Api.Tests.Controllers;

public sealed class CameraStreamResultTests
{
    private static readonly TimeSpan RenewEvery = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly IServiceProvider Services = new ServiceCollection()
        .AddSingleton<ClusterConnections>()
        .BuildServiceProvider();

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

    private sealed class Slot
    {
        private readonly Channel<int> renewed = Channel.CreateUnbounded<int>();
        public int Renewals;
        public bool Released;
        public CameraSlotRenewalResult RenewalResult { get; set; } = CameraSlotRenewalResult.Renewed;
        public FakeTimeProvider Clock { get; } = new();

        public CameraViewerSlot Lease() => new(
            () =>
            {
                renewed.Writer.TryWrite(Interlocked.Increment(ref Renewals));
                return Task.FromResult(RenewalResult);
            },
            () => { Released = true; return Task.CompletedTask; },
            RenewEvery,
            Clock);

        public async Task<int> RenewalAfterOnePeriodAsync()
        {
            Clock.Advance(RenewEvery);
            return await renewed.Reader.ReadAsync().AsTask().WaitAsync(HangGuard);
        }
    }

    [Fact]
    public async Task Releases_the_slot_when_the_stream_finishes_normally()
    {
        var (context, _) = Context();
        var slot = new Slot();

        await new CameraStreamResult(Upstream(Jpeg([1])), CameraMediaKind.Image, slot.Lease())
            .ExecuteResultAsync(context);

        slot.Released.Should().BeTrue();
    }

    [Fact]
    public async Task Releases_the_slot_when_the_viewer_disconnects_mid_stream()
    {
        using var disconnect = new CancellationTokenSource();
        var (context, _) = Context(disconnect.Token);
        var slot = new Slot();
        var upstream = Upstream(new StreamContent(new BlockingStream(disconnect)));

        var act = async () => await new CameraStreamResult(upstream, CameraMediaKind.Image, slot.Lease())
            .ExecuteResultAsync(context);

        await act.Should().NotThrowAsync("a closed tab is not an error");
        slot.Released.Should().BeTrue();
    }

    [Fact]
    public async Task Keeps_saying_the_viewer_is_still_there_while_the_stream_runs()
    {
        using var disconnect = new CancellationTokenSource();
        var (context, _) = Context(disconnect.Token);
        var slot = new Slot();
        var running = new CameraStreamResult(Upstream(new StreamContent(new HeldStream())), CameraMediaKind.Image, slot.Lease())
            .ExecuteResultAsync(context);

        (await slot.RenewalAfterOnePeriodAsync()).Should().Be(1);
        (await slot.RenewalAfterOnePeriodAsync()).Should().Be(2);
        (await slot.RenewalAfterOnePeriodAsync()).Should().Be(3);

        await disconnect.CancelAsync();
        await running.WaitAsync(HangGuard);
        slot.Released.Should().BeTrue();
    }

    [Fact]
    public async Task Stops_the_stream_when_a_late_slot_reclaim_is_refused()
    {
        using var disconnect = new CancellationTokenSource();
        var (context, body) = Context(disconnect.Token);
        var slot = new Slot { RenewalResult = CameraSlotRenewalResult.Refused };
        var running = new CameraStreamResult(Upstream(new StreamContent(new HeldStream())), CameraMediaKind.Image, slot.Lease())
            .ExecuteResultAsync(context);

        await slot.RenewalAfterOnePeriodAsync();
        await running.WaitAsync(HangGuard);

        slot.Renewals.Should().Be(1);
        slot.Released.Should().BeTrue();
        body.Length.Should().Be(0);
    }

    [Fact]
    public async Task Still_gives_the_slot_back_when_renewing_it_throws()
    {
        var (context, _) = Context();
        var clock = new FakeTimeProvider();
        var renewalThrew = new TaskCompletionSource();
        var released = false;
        var slot = new CameraViewerSlot(
            () =>
            {
                renewalThrew.TrySetResult();
                return Task.FromException<CameraSlotRenewalResult>(new InvalidOperationException("Redis is having a moment"));
            },
            () => { released = true; return Task.CompletedTask; },
            RenewEvery,
            clock);
        var body = new HeldStream();
        var running = new CameraStreamResult(Upstream(new StreamContent(body)), CameraMediaKind.Image, slot).ExecuteResultAsync(context);

        clock.Advance(RenewEvery);
        await renewalThrew.Task.WaitAsync(HangGuard);
        body.End();

        var act = async () => await running.WaitAsync(HangGuard);
        await act.Should().NotThrowAsync();
        released.Should().BeTrue();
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

    [Fact]
    public async Task Stops_renewing_once_the_stream_is_over()
    {
        var (context, _) = Context();
        var slot = new Slot();
        var body = new HeldStream();
        var running = new CameraStreamResult(Upstream(new StreamContent(body)), CameraMediaKind.Image, slot.Lease())
            .ExecuteResultAsync(context);
        await slot.RenewalAfterOnePeriodAsync();

        body.End();
        await running.WaitAsync(HangGuard);
        slot.Clock.Advance(RenewEvery * 3);

        slot.Renewals.Should().Be(1);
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

    private sealed class HeldStream : Stream
    {
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void End() => ended.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await ended.Task.WaitAsync(cancellationToken);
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
