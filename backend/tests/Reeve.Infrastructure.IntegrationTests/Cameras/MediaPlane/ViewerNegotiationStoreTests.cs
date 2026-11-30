using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.MediaPlane;

[Collection("InfrastructureIntegration")]
public sealed class ViewerNegotiationStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    private static ViewerNegotiationRecord Record(
        TimeSpan? ago = null,
        bool answered = true,
        bool planeSrflx = true,
        bool planePublicHost = false,
        bool viewerSrflx = true,
        ViewerNetwork network = ViewerNetwork.Outside,
        ViewerNegotiationResult result = ViewerNegotiationResult.Connected,
        ViewerIcePair? pair = ViewerIcePair.Stun,
        bool? iceConnected = null) =>
        new(Now - (ago ?? TimeSpan.FromMinutes(1)), answered, planeSrflx, planePublicHost, viewerSrflx, network,
            result, pair, iceConnected);

    private static async Task AddAsync(ReeveDbContext db, params ViewerNegotiationRecord[] records)
    {
        var store = new ViewerNegotiationStore(db);
        foreach (var record in records)
        {
            await store.AddAsync(record, CancellationToken.None);
        }
    }

    private static Task<MediaPlaneViewerStatsResponse> StatsAsync(ReeveDbContext db, TimeSpan? window = null) =>
        new ViewerNegotiationStore(db).ReadStatsAsync("24h", Now - (window ?? TimeSpan.FromHours(24)), CancellationToken.None);

    [Fact]
    public async Task Each_result_is_one_row_and_a_session_that_never_reported_is_stored_as_unreported()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        await AddAsync(
            db,
            Record(result: ViewerNegotiationResult.Connected, pair: ViewerIcePair.Lan),
            Record(result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(result: ViewerNegotiationResult.NoFallback, pair: null, iceConnected: true),
            Record(result: ViewerNegotiationResult.Unreported, pair: null));

        var rows = await db.MediaPlaneViewerNegotiations.AsNoTracking().OrderBy(row => row.Result).ToListAsync();
        rows.Select(row => (row.Result, row.Pair, row.IceConnected)).Should().Equal(
            ("connected", "lan", null),
            ("fell-back", null, false),
            ("no-fallback", null, true),
            ("unreported", null, null));
    }

    [Fact]
    public async Task A_pair_is_kept_for_a_success_and_the_ice_flag_for_a_failure_and_never_the_other_way_round()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        await AddAsync(
            db,
            Record(result: ViewerNegotiationResult.Connected, pair: ViewerIcePair.PublicPort, iceConnected: true),
            Record(result: ViewerNegotiationResult.FellBack, pair: ViewerIcePair.Stun, iceConnected: false));

        var rows = await db.MediaPlaneViewerNegotiations.AsNoTracking().OrderBy(row => row.Result).ToListAsync();
        rows[0].Should().Match<MediaPlaneViewerNegotiation>(row => row.Pair == "public-port" && row.IceConnected == null);
        rows[1].Should().Match<MediaPlaneViewerNegotiation>(row => row.Pair == null && row.IceConnected == false);
    }

    [Theory]
    [InlineData(ViewerNetwork.Home, "home")]
    [InlineData(ViewerNetwork.Outside, "outside")]
    [InlineData(ViewerNetwork.Unknown, "unknown")]
    public async Task The_viewer_network_is_stored_as_its_class(ViewerNetwork network, string stored)
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        await AddAsync(db, Record(network: network));

        (await db.MediaPlaneViewerNegotiations.AsNoTracking().SingleAsync()).ViewerNetwork.Should().Be(stored);
    }

    [Theory]
    [InlineData("viewer_network", "203.0.113.1")]
    [InlineData("viewer_network", "2001:db8::1")]
    [InlineData("result", "198.51.100.7")]
    [InlineData("pair", "203.0.113.1:5000")]
    public async Task A_column_that_holds_a_class_refuses_an_address(string column, string address)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var row = new Dictionary<string, string?>
        {
            ["viewer_network"] = "home",
            ["result"] = "connected",
            ["pair"] = "stun",
            [column] = address,
        };

        var insert = () => db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.media_plane_viewer_negotiations
                (id, started_at, answered, plane_srflx, plane_public_host, viewer_srflx, viewer_network, result, pair)
            VALUES ({Guid.NewGuid()}, {Now}, true, true, false, true, {row["viewer_network"]}, {row["result"]}, {row["pair"]})
            """);

        var failure = (await insert.Should().ThrowAsync<PostgresException>()).Which;
        failure.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task The_table_is_a_hypertable_on_its_start_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        var dimensions = await db.Database.SqlQuery<string>($"""
            SELECT column_name AS "Value" FROM timescaledb_information.dimensions
            WHERE hypertable_schema = 'telemetry' AND hypertable_name = 'media_plane_viewer_negotiations'
            """).ToListAsync();

        dimensions.Should().Equal("started_at");
    }

    [Fact]
    public async Task Stats_count_negotiations_and_answers_by_network_result_and_pair()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await AddAsync(
            db,
            Record(network: ViewerNetwork.Home, pair: ViewerIcePair.Lan),
            Record(network: ViewerNetwork.Home, pair: ViewerIcePair.Lan),
            Record(network: ViewerNetwork.Outside, pair: ViewerIcePair.Stun),
            Record(network: ViewerNetwork.Outside, answered: false, result: ViewerNegotiationResult.NoFallback, pair: null, iceConnected: false),
            Record(network: ViewerNetwork.Unknown, result: ViewerNegotiationResult.Unreported, pair: null));

        var stats = await StatsAsync(db);

        stats.Negotiations.Should().Be(5);
        stats.Answered.Should().Be(4);
        stats.Buckets.Should().BeEquivalentTo(
        [
            new MediaPlaneViewerStatsBucket("home", "connected", "lan", 2),
            new MediaPlaneViewerStatsBucket("outside", "connected", "stun", 1),
            new MediaPlaneViewerStatsBucket("outside", "no-fallback", null, 1),
            new MediaPlaneViewerStatsBucket("unknown", "unreported", null, 1),
        ]);
    }

    [Fact]
    public async Task Stats_leave_out_negotiations_older_than_the_window()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await AddAsync(db, Record(ago: TimeSpan.FromHours(23)), Record(ago: TimeSpan.FromHours(25)), Record(ago: TimeSpan.FromDays(3)));

        (await StatsAsync(db)).Negotiations.Should().Be(1);
        (await StatsAsync(db, TimeSpan.FromDays(30))).Negotiations.Should().Be(3);
    }

    [Fact]
    public async Task The_outside_failure_share_counts_only_failures_before_ICE_connected_among_answered_outside_negotiations()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await AddAsync(
            db,
            Record(result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(result: ViewerNegotiationResult.NoFallback, pair: null, iceConnected: false),
            Record(),
            Record(result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: true),
            Record(result: ViewerNegotiationResult.Unreported, pair: null),
            Record(answered: false, result: ViewerNegotiationResult.NoFallback, pair: null, iceConnected: false),
            Record(network: ViewerNetwork.Home, result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(network: ViewerNetwork.Unknown, result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false));

        var outside = (await StatsAsync(db)).Outside;

        outside.Should().Be(new MediaPlaneViewerFailureShare(6, 3, 2, 1, 1, 0.5));
    }

    [Fact]
    public async Task The_outside_share_is_empty_rather_than_zero_when_nothing_outside_was_answered()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await AddAsync(db, Record(network: ViewerNetwork.Home));

        (await StatsAsync(db)).Outside.Should().Be(new MediaPlaneViewerFailureShare(0, 0, 0, 0, 0, null));
    }

    [Fact]
    public async Task The_no_srflx_line_is_the_answered_viewers_without_a_srflx_while_the_plane_had_a_public_address()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await AddAsync(
            db,
            Record(viewerSrflx: false, network: ViewerNetwork.Unknown, result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(viewerSrflx: false, network: ViewerNetwork.Unknown, planeSrflx: false, planePublicHost: true,
                result: ViewerNegotiationResult.NoFallback, pair: null, iceConnected: false),
            Record(viewerSrflx: false, network: ViewerNetwork.Unknown, result: ViewerNegotiationResult.Unreported, pair: null),
            Record(viewerSrflx: true, result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(viewerSrflx: false, planeSrflx: false, planePublicHost: false, network: ViewerNetwork.Unknown,
                result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false),
            Record(viewerSrflx: false, answered: false, network: ViewerNetwork.Unknown,
                result: ViewerNegotiationResult.FellBack, pair: null, iceConnected: false));

        var noSrflx = (await StatsAsync(db)).NoSrflx;

        noSrflx.Should().Be(new MediaPlaneViewerFailureShare(3, 2, 1, 1, 1, 2d / 3));
    }

    [Fact]
    public async Task The_notice_needs_five_answered_negotiations_in_the_window_that_all_lack_an_off_LAN_address()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new ViewerNegotiationStore(db);
        var since = Now - TimeSpan.FromMinutes(15);
        for (var i = 1; i <= 4; i++)
        {
            await AddAsync(db, Record(ago: TimeSpan.FromMinutes(i), planeSrflx: false));
        }

        (await store.PlaneHasNoOffLanAddressAsync(since, CancellationToken.None)).Should().BeFalse("four is not five");

        await AddAsync(db, Record(ago: TimeSpan.FromMinutes(5), planeSrflx: false));
        (await store.PlaneHasNoOffLanAddressAsync(since, CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_notice_stays_silent_when_any_of_the_last_five_had_a_srflx_or_a_public_host(bool srflx, bool publicHost)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        for (var i = 1; i <= 4; i++)
        {
            await AddAsync(db, Record(ago: TimeSpan.FromMinutes(i), planeSrflx: false));
        }

        await AddAsync(db, Record(ago: TimeSpan.FromMinutes(5), planeSrflx: srflx, planePublicHost: publicHost));

        (await new ViewerNegotiationStore(db).PlaneHasNoOffLanAddressAsync(Now - TimeSpan.FromMinutes(15), CancellationToken.None))
            .Should().BeFalse();
    }

    [Fact]
    public async Task The_notice_looks_only_at_the_last_five_answered_negotiations_inside_the_window()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        for (var i = 1; i <= 5; i++)
        {
            await AddAsync(db, Record(ago: TimeSpan.FromMinutes(i), planeSrflx: false));
        }

        await AddAsync(
            db,
            Record(ago: TimeSpan.FromMinutes(9), planeSrflx: true),
            Record(ago: TimeSpan.FromSeconds(10), answered: false, planeSrflx: true),
            Record(ago: TimeSpan.FromMinutes(20), planeSrflx: true));

        (await new ViewerNegotiationStore(db).PlaneHasNoOffLanAddressAsync(Now - TimeSpan.FromMinutes(15), CancellationToken.None))
            .Should().BeTrue();

        (await new ViewerNegotiationStore(db).PlaneHasNoOffLanAddressAsync(Now - TimeSpan.FromMinutes(3), CancellationToken.None))
            .Should().BeFalse("only three fall inside a window of three minutes");
    }

    [Fact]
    public async Task Only_a_configured_session_leaves_a_row_and_an_unreported_one_leaves_it_as_unreported()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new SignalingStore(new ViewerNegotiationStore(db));
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddScoped<IViewerNegotiationStore>(_ => store);
        await using var provider = services.BuildServiceProvider();
        var recorder = new ViewerNegotiationRecorder(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new MediaPlaneMetrics(provider.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()),
            NullLogger<ViewerNegotiationRecorder>.Instance);

        var unconfigured = Session(recorder);
        await Offer(unconfigured);
        await unconfigured.DisposeAsync();

        var configured = Session(recorder);
        configured.ConfigureViewerIce(true);
        await Offer(configured);
        await configured.DisposeAsync();
        await store.Added.Task.WaitAsync(TimeSpan.FromSeconds(30));

        store.Calls.Should().Be(1);
        var row = await db.MediaPlaneViewerNegotiations.AsNoTracking().SingleAsync();
        row.Result.Should().Be("unreported");
        row.Answered.Should().BeTrue();
        row.StartedAt.Should().Be(Now);
    }

    private static async ValueTask Offer(MediaPlaneWebRtcSession session) =>
        await session.SendAsync(new CameraSignal(
            CameraSignalKind.Offer, Sdp: "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n"));

    private static MediaPlaneWebRtcSession Session(IViewerNegotiationRecorder recorder) =>
        new("cam",
            new MediaPlaneWhepClient(new HttpClient(new Answering()), Options.Create(new CameraMediaPlaneOptions
            {
                Enabled = true,
                SignallingAddress = new Uri("http://plane.invalid:8889/"),
                Username = "reeve",
                Password = "plane-password",
            }), NullLogger<MediaPlaneWhepClient>.Instance),
            new NoSink(), NullLogger.Instance,
            _ => Task.FromResult(false),
            _ => Task.FromResult(CameraWebRtcOpening.Refused(CameraEndReason.Unknown, "no")),
            recorder, new TestClock(Now));

    private sealed class Answering : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n"),
                    Headers = { Location = new Uri("/whep/session", UriKind.Relative) },
                }
                : new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    private sealed class NoSink : ICameraSignalSink
    {
        public ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class SignalingStore(IViewerNegotiationStore inner) : IViewerNegotiationStore
    {
        private int calls;

        public TaskCompletionSource Added { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => Volatile.Read(ref calls);

        public async Task AddAsync(ViewerNegotiationRecord record, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            await inner.AddAsync(record, cancellationToken);
            Added.TrySetResult();
        }

        public Task<MediaPlaneViewerStatsResponse> ReadStatsAsync(
            string window, DateTimeOffset since, CancellationToken cancellationToken) =>
            inner.ReadStatsAsync(window, since, cancellationToken);

        public Task<bool> PlaneHasNoOffLanAddressAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
            inner.PlaneHasNoOffLanAddressAsync(since, cancellationToken);
    }
}
