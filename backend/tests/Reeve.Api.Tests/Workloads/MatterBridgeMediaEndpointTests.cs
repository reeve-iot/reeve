using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Cameras;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions.Cameras;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Api.Tests.Workloads;

public sealed class MatterBridgeMediaEndpointTests
{
    private static readonly Guid BridgeInstance = MatterBridgeWellKnownIds.MatterBridge;
    private static readonly Guid OtherInstance = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid BridgeUser = new("22220000-3333-4444-5555-666677770001");
    private static readonly Guid CameraDevice = new("11110000-2222-3333-4444-555566660009");
    private static readonly Guid ForbiddenDevice = new("11110000-2222-3333-4444-55556666000f");

    private const string RawToken = "rwt_a-token-the-tests-never-assert-the-shape-of";

    private sealed class UtcNowClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed class LiveBodyStream : Stream
    {
        private readonly TaskCompletionSource firstChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool served;

        public Task FirstChunkServed => this.firstChunk.Task;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!this.served)
            {
                this.served = true;
                var chunk = "moof"u8;
                var taken = Math.Min(chunk.Length, buffer.Length);
                chunk[..taken].CopyTo(buffer.Span);
                this.firstChunk.TrySetResult();
                return taken;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private sealed class FakeUpstream : HttpMessageHandler
    {
        private readonly HttpStatusCode status;
        private readonly byte[] body;
        private readonly Stream? liveBody;

        public FakeUpstream(byte[] body, HttpStatusCode status = HttpStatusCode.OK, Stream? liveBody = null)
        {
            this.body = body;
            this.status = status;
            this.liveBody = liveBody;
        }

        public int Calls { get; private set; }

        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri;
            HttpContent content = this.liveBody is null
                ? new ByteArrayContent(this.body)
                : new StreamContent(this.liveBody);
            var message = new HttpResponseMessage(this.status) { Content = content };
            message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
            return Task.FromResult(message);
        }
    }

    private sealed class Harness
    {
        public required ICameraMediaAccess Access { get; init; }
        public required ICameraMediaOriginResolver Origins { get; init; }
        public required ICameraViewerSlotGate Slots { get; init; }
        public required IMatterBridgeMediaTicketService Tickets { get; init; }
        public required IWorkloadTokenService Tokens { get; init; }
        public required IWorkloadHandshakeRateLimiter RateLimiter { get; init; }
        public required FakeUpstream Upstream { get; init; }
        public required IServiceProvider Services { get; init; }
    }

    private static Harness BuildHarness(
        CameraMediaRoute? route = null,
        CameraMediaOrigin? origin = null,
        Exception? accessFailure = null,
        bool slotGranted = true,
        byte[]? upstreamBody = null,
        HttpStatusCode upstreamStatus = HttpStatusCode.OK,
        Guid? tokenInstance = null,
        Stream? upstreamLiveBody = null,
        IHostApplicationLifetime? lifetime = null)
    {
        var access = Substitute.For<ICameraMediaAccess>();
        if (accessFailure is not null)
        {
            access.ResolveAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).ThrowsAsync(accessFailure);
        }
        else
        {
            access.ResolveAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(route);
        }

        var origins = Substitute.For<ICameraMediaOriginResolver>();
        origins.ResolveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(origin);

        var slots = Substitute.For<ICameraViewerSlotGate>();
        slots.RenewInterval.Returns(TimeSpan.FromMinutes(5));
        slots.TryAcquireAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(slotGranted);

        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(
            new WorkloadTokenInfo(Guid.NewGuid(), tokenInstance ?? BridgeInstance, "rwt_abcd", DateTimeOffset.UtcNow, null, null, IsActive: true));

        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        rateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);

        var upstream = new FakeUpstream(upstreamBody ?? "fmp4-bytes"u8.ToArray(), upstreamStatus, upstreamLiveBody);
        var proxy = new CameraProxyClient(new HttpClient(upstream), NullLogger<CameraProxyClient>.Instance);

        var tickets = new MatterBridgeMediaTicketService(
            DataProtectionProvider.Create(nameof(MatterBridgeMediaEndpointTests)), new UtcNowClock());

        var services = new ServiceCollection();
        services.AddSingleton<ClusterConnections>();
        services.AddSingleton<Reeve.Api.Hubs.CredentialConnectionRegistry>();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(access);
        services.AddSingleton(origins);
        services.AddSingleton(slots);
        services.AddSingleton(tokens);
        services.AddSingleton(rateLimiter);
        services.AddSingleton(proxy);
        services.AddSingleton<IMatterBridgeMediaTicketService>(tickets);
        services.AddSingleton<IOptions<CameraMediaOptions>>(Options.Create(new CameraMediaOptions()));
        services.AddSingleton(TimeProvider.System);
        if (lifetime is not null)
        {
            services.AddSingleton(lifetime);
        }

        return new Harness
        {
            Access = access,
            Origins = origins,
            Slots = slots,
            Tickets = tickets,
            Tokens = tokens,
            RateLimiter = rateLimiter,
            Upstream = upstream,
            Services = services.BuildServiceProvider(),
        };
    }

    private static HttpContext BuildContext(
        Harness harness,
        string? authorization = "Bearer " + RawToken,
        string? ticket = null,
        string? queryString = null)
    {
        var context = new DefaultHttpContext { RequestServices = harness.Services };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = MatterBridgeWellKnownIds.MediaStreamPath;
        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }
        if (ticket is not null)
        {
            context.Request.Headers[MatterBridgeMediaEndpoint.TicketHeader] = ticket;
        }
        if (queryString is not null)
        {
            context.Request.QueryString = new QueryString(queryString);
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static CameraMediaRoute Camera(Guid? deviceId = null) =>
        new(PluginInstanceId: new Guid("33330000-4444-5555-6666-777788880001"), ExternalId: "cam-1", DeviceType: DeviceType.Camera);

    private static CameraMediaOrigin Origin(string? mse = "/api/stream.mp4") =>
        new(new Uri("http://192.0.2.10:1984"), SnapshotPath: "/api/frame.jpeg", MseStreamPath: mse);

    private static string ValidTicket(Harness harness, Guid? device = null, Guid? instance = null) =>
        harness.Tickets.Issue(
            new MatterBridgeMediaTicket(device ?? CameraDevice, BridgeUser, instance ?? BridgeInstance),
            TimeSpan.FromMinutes(2));

    [Fact]
    public async Task Answers_401_and_touches_nothing_when_there_is_no_bearer()
    {
        var harness = BuildHarness(Camera(), Origin());
        var context = BuildContext(harness, authorization: null, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        await harness.Access.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Answers_429_before_looking_up_any_token_when_the_source_is_out_of_attempts()
    {
        var harness = BuildHarness(Camera(), Origin());
        harness.RateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(false);
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        await harness.Tokens.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Keeps_the_attempt_counted_for_a_bad_token_and_refunds_it_for_an_admitted_request()
    {
        var refused = BuildHarness(Camera(), Origin());
        refused.Tokens.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns((WorkloadTokenInfo?)null);
        await MatterBridgeMediaEndpoint.HandleForTestAsync(BuildContext(refused, ticket: ValidTicket(refused)));

        var admitted = BuildHarness(Camera(), Origin());
        await MatterBridgeMediaEndpoint.HandleForTestAsync(BuildContext(admitted, ticket: ValidTicket(admitted)));

        await refused.RateLimiter.DidNotReceiveWithAnyArgs().ReleaseAsync(default, default);
        await admitted.RateLimiter.Received(1).ReleaseAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refunds_the_attempt_once_the_token_resolves_even_when_the_ticket_is_stale()
    {
        var harness = BuildHarness(Camera(), Origin());
        var context = BuildContext(harness, ticket: "a-ticket-that-expired-or-was-never-ours");

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await harness.RateLimiter.Received(1).ReleaseAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ignores_a_token_in_the_query_string()
    {
        var harness = BuildHarness(Camera(), Origin());
        var context = BuildContext(
            harness, authorization: null, ticket: ValidTicket(harness), queryString: "?access_token=" + RawToken);

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task Answers_401_for_a_token_that_does_not_resolve()
    {
        var harness = BuildHarness(Camera(), Origin());
        harness.Tokens.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns((WorkloadTokenInfo?)null);
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Answers_403_when_the_bearer_is_good_but_no_ticket_was_presented()
    {
        var harness = BuildHarness(Camera(), Origin());
        var context = BuildContext(harness, ticket: null);

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await harness.Access.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
    }

    [Fact]
    public async Task Answers_403_for_a_ticket_that_was_edited()
    {
        var harness = BuildHarness(Camera(), Origin());
        var issued = ValidTicket(harness);
        var index = issued.Length / 2;
        var edited = issued[..index] + (issued[index] == 'A' ? 'B' : 'A') + issued[(index + 1)..];
        var context = BuildContext(harness, ticket: edited);

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await harness.Access.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
    }

    [Fact]
    public async Task Answers_403_when_the_ticket_belongs_to_a_different_instance_than_the_token()
    {
        var harness = BuildHarness(Camera(), Origin(), tokenInstance: OtherInstance);
        var context = BuildContext(harness, ticket: ValidTicket(harness, instance: BridgeInstance));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await harness.Access.DidNotReceiveWithAnyArgs().ResolveAsync(default, default, default);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Serves_the_device_the_ticket_names_and_not_one_from_the_query_string()
    {
        var harness = BuildHarness(Camera(), Origin());
        var context = BuildContext(
            harness,
            ticket: ValidTicket(harness, device: CameraDevice),
            queryString: $"?deviceId={ForbiddenDevice}&id={ForbiddenDevice}");

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        await harness.Access.Received(1).ResolveAsync(BridgeUser, CameraDevice, Arg.Any<CancellationToken>());
        await harness.Access.DidNotReceive().ResolveAsync(Arg.Any<Guid>(), ForbiddenDevice, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reads_as_the_identity_the_ticket_recorded()
    {
        var harness = BuildHarness(Camera(), Origin());
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        await harness.Access.Received(1).ResolveAsync(BridgeUser, CameraDevice, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Answers_403_when_the_device_is_no_longer_visible_to_the_bridge()
    {
        var harness = BuildHarness(accessFailure: new DeviceAccessDeniedException(CameraDevice));
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Answers_403_when_the_device_has_been_deleted()
    {
        var harness = BuildHarness(accessFailure: new DeviceNotFoundException(CameraDevice));
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task Answers_404_when_the_device_is_not_a_camera()
    {
        var harness = BuildHarness(route: null, origin: Origin());
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task Answers_503_when_the_owning_plugin_cannot_say_where_the_media_is()
    {
        var harness = BuildHarness(Camera(), origin: null);
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task Answers_404_when_the_camera_has_no_continuous_stream()
    {
        var harness = BuildHarness(Camera(), Origin(mse: null));
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Answers_429_without_dialling_the_camera_when_the_viewer_budget_is_full()
    {
        var harness = BuildHarness(Camera(), Origin(), slotGranted: false);
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        harness.Upstream.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Streams_the_upstream_body_through_and_gives_the_slot_back()
    {
        var harness = BuildHarness(Camera(), Origin(), upstreamBody: "moof-and-mdat"u8.ToArray());
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ReadBody(context).Should().Be("moof-and-mdat");
        harness.Upstream.LastUri.Should().Be(new Uri("http://192.0.2.10:1984/api/stream.mp4"));
        await harness.Slots.Received(1).ReleaseAsync(CameraDevice, Arg.Any<string>());
    }

    [Fact]
    public async Task Says_the_camera_is_unavailable_in_its_own_words_when_the_workload_answers_badly()
    {
        var harness = BuildHarness(Camera(), Origin(), upstreamStatus: HttpStatusCode.Unauthorized);
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        await MatterBridgeMediaEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
        ReadBody(context).Should().NotContain("Unauthorized");
        await harness.Slots.Received(1).ReleaseAsync(CameraDevice, Arg.Any<string>());
    }

    [Fact]
    public async Task Gives_the_viewer_slot_back_exactly_once_when_the_controller_vanishes_mid_stream()
    {
        using var body = new LiveBodyStream();
        var harness = BuildHarness(Camera(), Origin(), upstreamLiveBody: body);
        var context = BuildContext(harness, ticket: ValidTicket(harness));
        using var controllerGone = new CancellationTokenSource();
        context.RequestAborted = controllerGone.Token;

        var serving = MatterBridgeMediaEndpoint.HandleForTestAsync(context);
        await body.FirstChunkServed.WaitAsync(TimeSpan.FromSeconds(30));

        await controllerGone.CancelAsync();

        await serving;

        await harness.Slots.Received(1).ReleaseAsync(CameraDevice, Arg.Any<string>());
    }

    [Fact]
    public async Task Ends_the_stream_and_gives_the_slot_back_when_the_host_stops()
    {
        using var body = new LiveBodyStream();
        var host = new Reeve.Api.Tests.Http.StoppingHost();
        var harness = BuildHarness(Camera(), Origin(), upstreamLiveBody: body, lifetime: host);
        var context = BuildContext(harness, ticket: ValidTicket(harness));

        var serving = MatterBridgeMediaEndpoint.HandleForTestAsync(context);
        await body.FirstChunkServed.WaitAsync(TimeSpan.FromSeconds(30));

        host.StopApplication();

        await serving.WaitAsync(TimeSpan.FromSeconds(15));
        await harness.Slots.Received(1).ReleaseAsync(CameraDevice, Arg.Any<string>());
    }

    private static string ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEnd();
    }
}
