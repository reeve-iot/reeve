using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests.BabyMonitor;

public sealed class RoomStillSourceTests
{
    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Picture(byte[] bytes, string type = "image/jpeg")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return response;
    }

    private static async Task<(byte[]? Result, Answering Handler)> ReadAsync(Func<HttpRequestMessage, HttpResponseMessage> answer, Guid? camera = null)
    {
        var handler = new Answering(answer);
        using var http = new HttpClient(handler);
        var source = new RoomStillSource(http, new FakeSessionManager(), TimeProvider.System);
        return (await source.GetAsync(camera ?? Guid.NewGuid(), CancellationToken.None), handler);
    }

    [Fact]
    public async Task A_snapshot_is_returned_from_the_cameras_snapshot_route()
    {
        var camera = Guid.NewGuid();

        var (result, handler) = await ReadAsync(_ => Picture([1, 2, 3]), camera);

        result.Should().Equal(1, 2, 3);
        handler.Paths.Should().Equal($"/api/devices/{camera}/camera/snapshot");
    }

    [Fact]
    public async Task A_camera_without_a_snapshot_gives_no_picture_rather_than_an_error()
    {
        var (result, _) = await ReadAsync(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        result.Should().BeNull();
    }

    [Fact]
    public async Task A_body_that_is_not_an_image_is_not_shown()
    {
        var (result, _) = await ReadAsync(_ => Picture([1], "text/html"));

        result.Should().BeNull();
    }

    [Fact]
    public async Task A_picture_larger_than_the_limit_is_not_read()
    {
        var (result, _) = await ReadAsync(_ => Picture(new byte[RoomStillSource.MaxBytes + 1]));

        result.Should().BeNull();
    }

    [Fact]
    public async Task A_network_failure_gives_no_picture()
    {
        using var http = new HttpClient(new Answering(_ => throw new HttpRequestException("down")));
        var source = new RoomStillSource(http, new FakeSessionManager(), TimeProvider.System);

        (await source.GetAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    private sealed class CountingStream(long length) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - BytesRead);
            BytesRead += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Chunked(Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        content.Headers.ContentLength = null;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task A_chunked_picture_larger_than_the_limit_is_not_read_past_it()
    {
        var body = new CountingStream(RoomStillSource.MaxBytes * 3L);

        var (result, _) = await ReadAsync(_ => Chunked(body));

        result.Should().BeNull();
        body.BytesRead.Should().BeLessThanOrEqualTo(RoomStillSource.MaxBytes + 81920);
    }

    [Fact]
    public async Task A_chunked_picture_within_the_limit_is_returned_whole()
    {
        var (result, _) = await ReadAsync(_ => Chunked(new MemoryStream([4, 5, 6, 7])));

        result.Should().Equal(4, 5, 6, 7);
    }

    [Fact]
    public async Task An_empty_body_gives_no_picture()
    {
        var (result, _) = await ReadAsync(_ => Picture([]));

        result.Should().BeNull();
    }

    [Fact]
    public async Task A_hung_snapshot_gives_up_at_the_budget()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var http = new HttpClient(new Hanging());
        var source = new RoomStillSource(http, new FakeSessionManager(), clock);

        var pending = source.GetAsync(Guid.NewGuid(), CancellationToken.None);
        clock.Advance(RoomStillSource.Budget + TimeSpan.FromSeconds(1));

        (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
    }

    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
