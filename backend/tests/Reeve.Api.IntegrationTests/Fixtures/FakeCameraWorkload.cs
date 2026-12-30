using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Reeve.Api.IntegrationTests.Fixtures;

/// <summary>A camera workload on a real loopback socket, so media tests exercise the actual proxy
/// path — chunked bodies, upstream cancellation and all — not a substituted HttpClient.</summary>
internal sealed class FakeCameraWorkload : IAsyncDisposable
{
    /// <summary>An fMP4 HLS playlist shaped like RFC 8216 (not a captured real one); what the tests
    /// rely on is that every URI in it is relative.</summary>
    public const string Playlist = """
        #EXTM3U
        #EXT-X-VERSION:7
        #EXT-X-TARGETDURATION:1
        #EXT-X-MEDIA-SEQUENCE:0
        #EXT-X-MAP:URI="init.mp4?id=7f3a"
        #EXTINF:1.000,
        segment.mp4?id=7f3a&n=0
        #EXTINF:1.000,
        segment.mp4?id=7f3a&n=1

        """;

    /// <summary>What go2rtc advertises for the captured stream, kept wrong on purpose: High 4.1 for
    /// samples that are really Main 5.0. It is one of the sources the backend must not trust.</summary>
    public const string AdvertisedContentType = "video/mp4; codecs=\"avc1.640029\"";

    private readonly ConcurrentQueue<string> requested = new();
    private WebApplication app = null!;
    private int openStreams;
    private int requests;

    /// <summary>The captured head of a live camera's fMP4 stream.</summary>
    public static byte[] StreamHead { get; } = File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "Cameras", "fixtures", "go2rtc-fmp4-head.bin"));

    /// <summary>The origin a plugin would hand back for this workload.</summary>
    public Uri BaseUri { get; private set; } = null!;

    /// <summary>How many stream requests the workload is currently serving.</summary>
    public int OpenStreams => Volatile.Read(ref openStreams);

    /// <summary>Every request that reached the workload, so a route that must not dial it is provable.</summary>
    public int Requests => Volatile.Read(ref requests);

    /// <summary>Every path the backend has asked this workload for, in order — including ones it 404'd.</summary>
    public IReadOnlyCollection<string> RequestedPaths => requested.ToArray();

    public static async Task<FakeCameraWorkload> StartAsync()
    {
        var workload = new FakeCameraWorkload();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddLogging(logging => logging.ClearProviders());
        var app = builder.Build();

        // Recorded before routing, so a request that reaches the workload and 404s is still visible.
        // The negative assertions in the media tests are the reason this exists.
        app.Use((context, next) =>
        {
            Interlocked.Increment(ref workload.requests);
            workload.requested.Enqueue(context.Request.Path + context.Request.QueryString);
            return next(context);
        });

        // Frigate's real configuration document holds the camera's RTSP URL, credentials and all. It is
        // mapped here precisely so a test can assert the backend never asked for it.
        app.MapGet("/api/config", () => Results.Json(new
        {
            cameras = new { driveway = new { ffmpeg = new { inputs = new[] { "rtsp://admin:hunter2@10.0.0.7/h264" } } } },
        }));

        app.MapGet("/api/events/{eventId}/snapshot.jpg", async (string eventId, HttpContext context) =>
        {
            context.Response.ContentType = "image/jpeg";
            await context.Response.Body.WriteAsync(new byte[] { 9, 9, 9 }, context.RequestAborted);
        });

        app.MapGet("/api/events/{eventId}/clip.mp4", async (string eventId, HttpContext context) =>
        {
            context.Response.ContentType = "video/mp4";
            await context.Response.Body.WriteAsync(new byte[] { 4, 4, 4 }, context.RequestAborted);
        });

        app.MapGet("/api/frame.jpeg", async (HttpContext context) =>
        {
            context.Response.ContentType = "image/jpeg";
            await context.Response.Body.WriteAsync(new byte[] { 1, 2, 3 }, context.RequestAborted);
        });

        app.MapGet("/api/empty.jpeg", (HttpContext context) =>
        {
            context.Response.ContentType = "image/jpeg";
        });

        // Real captured fMP4, then held open the way a live camera holds a connection. It has to be
        // real: the backend parses this stream to work out what to tell the browser about it.
        app.MapGet("/api/stream.mp4", (HttpContext context) =>
            workload.HoldOpenAsync(context, AdvertisedContentType, StreamHead));

        // A workload that answers its headers and then sends nothing a client could play.
        app.MapGet("/api/notmp4.mp4", (HttpContext context) =>
            workload.HoldOpenAsync(context, "video/mp4", "definitely not an mp4"u8.ToArray()));

        // Every URI in this playlist is relative — the reason a byte-for-byte proxy of it doesn't work.
        app.MapGet("/api/index.m3u8", async (HttpContext context) =>
        {
            context.Response.ContentType = "application/vnd.apple.mpegurl";
            await context.Response.WriteAsync(Playlist, context.RequestAborted);
        });

        app.MapGet("/api/init.mp4", (HttpContext context) =>
            context.Response.Body.WriteAsync(new byte[] { 0, 0, 0, 24 }, context.RequestAborted).AsTask());

        app.MapGet("/api/segment.mp4", (HttpContext context) =>
            context.Response.Body.WriteAsync(new byte[] { 5, 5, 5 }, context.RequestAborted).AsTask());

        // Accepts the request and never answers it — the case ConnectTimeout does not cover.
        app.MapGet("/api/mute.jpeg", (HttpContext context) => Silence(context.RequestAborted));

        // The same silence on an event-scoped path, so a test can hold event-media slots open.
        app.MapGet("/api/events/{eventId}/mute.mp4", (HttpContext context, string eventId) => Silence(context.RequestAborted));

        await app.StartAsync();
        workload.app = app;
        workload.BaseUri = new Uri(app.Urls.First());
        return workload;
    }

    /// <summary>A loopback address nothing is listening on, for the unreachable-workload case.</summary>
    public static Uri DeadOrigin()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new Uri($"http://127.0.0.1:{port}");
    }

    private async Task HoldOpenAsync(HttpContext context, string contentType, byte[] firstChunk)
    {
        Interlocked.Increment(ref openStreams);
        try
        {
            context.Response.ContentType = contentType;
            await context.Response.Body.WriteAsync(firstChunk, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Silence(context.RequestAborted);
        }
        finally
        {
            Interlocked.Decrement(ref openStreams);
        }
    }

    private static async Task Silence(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The backend gave up, or the viewer did. Either way the workload is done here.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
