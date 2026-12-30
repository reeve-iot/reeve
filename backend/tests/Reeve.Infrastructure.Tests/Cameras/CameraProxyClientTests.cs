using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraProxyClientTests
{
    private sealed class Upstream : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string ContentType { get; set; } = "image/jpeg";
        public byte[] Body { get; set; } = [1, 2, 3, 4];
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            var response = new HttpResponseMessage(Status) { Content = new ByteArrayContent(Body) };
            response.Content.Headers.ContentType = new(ContentType);
            return Task.FromResult(response);
        }
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CameraProxyClient Client(HttpMessageHandler upstream, TimeProvider? time = null) =>
        new(new HttpClient(upstream), NullLogger<CameraProxyClient>.Instance, time);

    [Fact]
    public async Task Opens_the_upstream_and_hands_back_its_content_type_and_body()
    {
        var upstream = new Upstream();

        using var opened = await Client(upstream).OpenAsync(
            new Uri("http://wl:1984/api/frame.jpeg?src=cam"), headers: null, CancellationToken.None);

        opened.StatusCode.Should().Be(HttpStatusCode.OK);
        opened.ContentType.Should().Be("image/jpeg");
        (await ReadAllAsync(opened)).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task Passes_the_headers_the_plugin_asked_for()
    {
        var upstream = new Upstream();

        using var _ = await Client(upstream).OpenAsync(
            new Uri("http://wl:1984/api/frame.jpeg"),
            new Dictionary<string, string> { ["X-Api-Key"] = "shibboleth" },
            CancellationToken.None);

        upstream.LastRequest!.Headers.GetValues("X-Api-Key").Should().ContainSingle().Which.Should().Be("shibboleth");
    }

    [Fact]
    public async Task Returns_before_the_body_has_been_read()
    {
        var upstream = new SlowBodyUpstream();

        using var opened = await Client(upstream).OpenAsync(
            new Uri("http://wl:1984/api/stream.mp4"), null, CancellationToken.None);

        opened.StatusCode.Should().Be(HttpStatusCode.OK);
        upstream.BodyWasRead.Should().BeFalse();
    }

    [Fact]
    public async Task Returns_before_a_real_socket_has_sent_any_body()
    {
        using var workload = new SilentBodyWorkload();

        using var opened = await Client(new SocketsHttpHandler())
            .OpenAsync(workload.Uri, null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        opened.StatusCode.Should().Be(HttpStatusCode.OK);
        opened.ContentType.Should().Be("video/mp4");
        workload.BodyWasSent.Should().BeFalse("the headers alone must be enough to return");

        workload.SendBody();
        (await ReadAllAsync(opened)).Should().Equal(7, 7, 7);
    }

    [Fact]
    public async Task Surfaces_an_upstream_failure_as_a_status_rather_than_an_exception()
    {
        var upstream = new Upstream { Status = HttpStatusCode.InternalServerError };

        using var opened = await Client(upstream).OpenAsync(
            new Uri("http://wl:1984/api/frame.jpeg"), null, CancellationToken.None);

        opened.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Reports_an_unreachable_workload_as_unavailable()
    {
        var client = new CameraProxyClient(
            new HttpClient(new ThrowingUpstream()), NullLogger<CameraProxyClient>.Instance);

        var act = async () => await client.OpenAsync(new Uri("http://wl:1984/x"), null, CancellationToken.None);

        await act.Should().ThrowAsync<CameraUpstreamUnavailableException>();
    }

    [Fact]
    public async Task Gives_up_on_a_workload_that_never_answers_the_connect()
    {
        // The connect never completes on its own, as against a host that drops the SYN, without depending on how the
        // machine's network treats a real unroutable address.
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(300),
            ConnectCallback = async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new UnreachableException();
            },
        };
        var client = new CameraProxyClient(
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            NullLogger<CameraProxyClient>.Instance);

        var act = async () => await client.OpenAsync(new Uri("http://wl:1984/x"), null, CancellationToken.None)
            .WaitAsync(Patience);

        await act.Should().ThrowAsync<CameraUpstreamUnavailableException>();
    }

    [Fact]
    public async Task Gives_up_on_a_workload_that_accepts_the_connection_and_then_says_nothing()
    {
        using var workload = new MuteWorkload();
        var time = new FakeTimeProvider();
        var open = Client(new SocketsHttpHandler(), time).OpenAsync(
            workload.Uri, null, CancellationToken.None, deadline: TimeSpan.FromMilliseconds(500));
        await workload.RequestReceived.WaitAsync(Patience);

        time.Advance(TimeSpan.FromMilliseconds(500));

        await open.Invoking(o => o.WaitAsync(Patience)).Should().ThrowAsync<CameraUpstreamUnavailableException>();
    }

    [Fact]
    public async Task Waits_indefinitely_for_headers_when_no_deadline_was_asked_for()
    {
        using var workload = new MuteWorkload();
        var time = new FakeTimeProvider();
        var open = Client(new SocketsHttpHandler(), time).OpenAsync(workload.Uri, null, CancellationToken.None);
        await workload.RequestReceived.WaitAsync(Patience);

        time.Advance(TimeSpan.FromDays(1));
        await workload.AnswerAsync();

        using var opened = await open.WaitAsync(Patience);
        opened.StatusCode.Should().Be(HttpStatusCode.OK, "a stream has no reason to give up on a quiet camera");
    }

    [Fact]
    public async Task Leaves_the_body_alive_once_the_headers_have_landed()
    {
        using var workload = new SilentBodyWorkload();
        var time = new FakeTimeProvider();

        using var opened = await Client(new SocketsHttpHandler(), time)
            .OpenAsync(workload.Uri, null, CancellationToken.None, deadline: TimeSpan.FromSeconds(30))
            .WaitAsync(Patience);

        time.Advance(TimeSpan.FromSeconds(29));
        workload.SendBody();

        (await ReadAllAsync(opened)).Should().Equal(7, 7, 7);
    }

    [Fact]
    public async Task Gives_up_on_a_camera_that_stops_in_the_middle_of_a_picture()
    {
        using var workload = new HalfPictureWorkload();
        var time = new FakeTimeProvider();
        using var opened = await Client(new SocketsHttpHandler(), time)
            .OpenAsync(workload.Uri, null, CancellationToken.None, deadline: TimeSpan.FromSeconds(5))
            .WaitAsync(Patience);
        var half = new byte[HalfPictureWorkload.HalfLength];
        await opened.Body.ReadExactlyAsync(half).AsTask().WaitAsync(Patience);
        var rest = opened.Body.ReadAsync(new byte[16]).AsTask();

        time.Advance(TimeSpan.FromSeconds(5));

        await rest.Invoking(r => r.WaitAsync(Patience)).Should().ThrowAsync<CameraUpstreamUnavailableException>();
    }

    [Fact]
    public async Task Does_not_count_the_time_in_which_nobody_reads_against_the_camera()
    {
        using var workload = new HalfPictureWorkload();
        var time = new FakeTimeProvider();
        using var opened = await Client(new SocketsHttpHandler(), time)
            .OpenAsync(workload.Uri, null, CancellationToken.None, deadline: TimeSpan.FromSeconds(5))
            .WaitAsync(Patience);
        await opened.Body.ReadExactlyAsync(new byte[HalfPictureWorkload.HalfLength]).AsTask().WaitAsync(Patience);

        time.Advance(TimeSpan.FromHours(1));
        workload.SendTheRest();

        (await ReadAllAsync(opened).WaitAsync(Patience)).Should().Equal(4, 5, 6);
    }

    [Fact]
    public async Task Adds_up_every_wait_for_the_camera_against_one_deadline()
    {
        var first = new TaskCompletionSource<int>();
        var second = new TaskCompletionSource<int>();
        var time = new FakeTimeProvider();
        using var opened = await Client(new StepwiseUpstream(first.Task, second.Task), time).OpenAsync(
            new Uri("http://wl:1984/api/frame.jpeg"), null, CancellationToken.None, deadline: TimeSpan.FromSeconds(5));
        var firstRead = opened.Body.ReadAsync(new byte[1]).AsTask();
        time.Advance(TimeSpan.FromSeconds(3));
        first.SetResult(1);
        await firstRead.WaitAsync(Patience);
        var secondRead = opened.Body.ReadAsync(new byte[1]).AsTask();

        time.Advance(TimeSpan.FromSeconds(2));

        await secondRead.Invoking(r => r.WaitAsync(Patience)).Should().ThrowAsync<CameraUpstreamUnavailableException>();
    }

    [Fact]
    public async Task Waits_indefinitely_for_the_rest_of_a_stream_when_no_deadline_was_asked_for()
    {
        using var workload = new HalfPictureWorkload();
        var time = new FakeTimeProvider();
        using var opened = await Client(new SocketsHttpHandler(), time)
            .OpenAsync(workload.Uri, null, CancellationToken.None)
            .WaitAsync(Patience);
        var half = new byte[HalfPictureWorkload.HalfLength];
        await opened.Body.ReadExactlyAsync(half).AsTask().WaitAsync(Patience);
        var rest = ReadAllAsync(opened);

        time.Advance(TimeSpan.FromDays(1));
        workload.SendTheRest();

        (await rest.WaitAsync(Patience)).Should().Equal(4, 5, 6);
    }

    [Fact]
    public async Task Lets_a_readers_own_cancellation_through_untouched_while_the_deadline_still_runs()
    {
        using var workload = new HalfPictureWorkload();
        using var reader = new CancellationTokenSource();
        using var opened = await Client(new SocketsHttpHandler(), new FakeTimeProvider())
            .OpenAsync(workload.Uri, null, CancellationToken.None, deadline: TimeSpan.FromSeconds(5))
            .WaitAsync(Patience);
        await opened.Body.ReadExactlyAsync(new byte[HalfPictureWorkload.HalfLength]).AsTask().WaitAsync(Patience);
        var rest = opened.Body.ReadAsync(new byte[16], reader.Token).AsTask();

        await reader.CancelAsync();

        await rest.Invoking(r => r.WaitAsync(Patience)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Lets_the_callers_own_cancellation_through_untouched()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var client = Client(new ThrowingUpstream());

        var act = async () => await client.OpenAsync(new Uri("http://wl:1984/x"), null, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Closes_the_upstream_response_when_it_cannot_be_wrapped()
    {
        var upstream = new UnwrappableUpstream();

        var act = async () => await Client(upstream).OpenAsync(
            new Uri("http://wl:1984/api/frame.jpeg"), null, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        upstream.ResponseWasDisposed.Should().BeTrue();
    }

    private sealed class UnwrappableUpstream : HttpMessageHandler
    {
        private readonly UnreadableContent content = new();

        public bool ResponseWasDisposed => content.WasDisposed;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        private sealed class UnreadableContent : HttpContent
        {
            public bool WasDisposed { get; private set; }

            protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
                => throw new IOException("the connection went away");

            protected override Task<Stream> CreateContentReadStreamAsync()
                => throw new IOException("the connection went away");

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => throw new IOException("the connection went away");

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                WasDisposed = true;
                base.Dispose(disposing);
            }
        }
    }

    private sealed class ThrowingUpstream : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("connection refused");
        }
    }

    private sealed class StepwiseUpstream(params Task<int>[] reads) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StepwiseStream(reads)) });

        private sealed class StepwiseStream(Task<int>[] reads) : MemoryStream
        {
            private int next;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => await reads[next++].WaitAsync(cancellationToken);
        }
    }

    private sealed class SlowBodyUpstream : HttpMessageHandler
    {
        private readonly LazyContent content = new();

        public bool BodyWasRead => content.WasRead;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        private sealed class LazyContent : HttpContent
        {
            private static readonly byte[] Payload = [9, 9, 9];

            public bool WasRead { get; private set; }

            public LazyContent() => Headers.ContentType = new("video/mp4");

            protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
                => new SignallingStream(Payload, () => WasRead = true);

            protected override Task<Stream> CreateContentReadStreamAsync()
                => Task.FromResult(CreateContentReadStream(CancellationToken.None));

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                WasRead = true;
                await stream.WriteAsync(Payload);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = Payload.Length;
                return true;
            }
        }

        private sealed class SignallingStream(byte[] payload, Action onRead) : Stream
        {
            private readonly MemoryStream inner = new(payload, writable: false);

            public override int Read(byte[] buffer, int offset, int count)
            {
                onRead();
                return inner.Read(buffer, offset, count);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            {
                onRead();
                return inner.ReadAsync(buffer, cancellationToken);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class SilentBodyWorkload : IDisposable
    {
        private readonly TcpListener listener;
        private readonly TaskCompletionSource bodyRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool bodySent;

        public SilentBodyWorkload()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/stream.mp4");
            _ = Task.Run(ServeAsync);
        }

        public Uri Uri { get; }

        public bool BodyWasSent => bodySent;

        public void SendBody() => bodyRequested.TrySetResult();

        private async Task ServeAsync()
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();

            await HttpRequestHead.ReadAsync(stream);

            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nTransfer-Encoding: chunked\r\n\r\n"));
            await stream.FlushAsync();

            await bodyRequested.Task;
            bodySent = true;
            await stream.WriteAsync(Encoding.ASCII.GetBytes("3\r\n"));
            await stream.WriteAsync(new byte[] { 7, 7, 7 });
            await stream.WriteAsync(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n"));
            await stream.FlushAsync();
        }

        public void Dispose() => listener.Dispose();
    }

    private sealed class HalfPictureWorkload : IDisposable
    {
        public const int HalfLength = 3;

        private readonly TcpListener listener;
        private readonly TaskCompletionSource<bool> restRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HalfPictureWorkload()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/frame.jpeg");
            _ = Task.Run(ServeAsync);
        }

        public Uri Uri { get; }

        public void SendTheRest() => restRequested.TrySetResult(true);

        private async Task ServeAsync()
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await HttpRequestHead.ReadAsync(stream);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: 6\r\n\r\n"));
            await stream.WriteAsync(new byte[] { 1, 2, 3 });
            await stream.FlushAsync();
            if (await restRequested.Task)
            {
                await stream.WriteAsync(new byte[] { 4, 5, 6 });
            }
        }

        public void Dispose()
        {
            restRequested.TrySetResult(false);
            listener.Dispose();
        }
    }

    private sealed class MuteWorkload : IDisposable
    {
        private readonly TcpListener listener;
        private readonly List<TcpClient> accepted = [];
        private readonly TaskCompletionSource<NetworkStream> requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MuteWorkload()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/frame.jpeg");
            _ = Task.Run(AcceptAsync);
        }

        public Uri Uri { get; }

        public Task RequestReceived => requested.Task;

        public async Task AnswerAsync()
        {
            var stream = await requested.Task;
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
            await stream.FlushAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync();
                    lock (accepted)
                    {
                        accepted.Add(client);
                    }

                    var stream = client.GetStream();
                    _ = await stream.ReadAsync(new byte[4096]);
                    requested.TrySetResult(stream);
                }
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            listener.Dispose();
            lock (accepted)
            {
                foreach (var client in accepted)
                {
                    client.Dispose();
                }
            }
        }
    }

    private static async Task<byte[]> ReadAllAsync(CameraUpstreamResponse response)
    {
        using var buffer = new MemoryStream();
        await response.Body.CopyToAsync(buffer);
        return buffer.ToArray();
    }
}
