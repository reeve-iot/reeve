using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public partial class MediaPlaneCameraPathsTests
{
    private static readonly Guid Instance = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private const string Camera = "doorbell";
    private const string IngestSecret = "an-ingest-secret-the-replicas-share";
    private const string AddressOfA = "http://10.1.1.155:8080/";
    private const string AddressOfB = "http://10.1.3.235:8080/";

    public interface IPlanePlugin : IReevePlugin, ICameraPlaneIngestSource;

    private sealed class SharedPlane : HttpMessageHandler
    {
        private readonly Dictionary<string, string> paths = [];

        public List<(HttpMethod Method, string Path)> Calls { get; } = [];

        public string? AnotherReplicaAddsFirst { get; set; }

        public string? Holding(string path) => paths.GetValueOrDefault(path);

        public void AlreadyHolds(string path, string source) => paths[path] = source;

        public int Count(string verb) =>
            Calls.Count(call => call.Path.Contains($"/config/paths/{verb}/", StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, path));
            var name = path.Split('/').Last();

            if (path.Contains("/config/paths/add/", StringComparison.Ordinal))
            {
                if (AnotherReplicaAddsFirst is { } theirs)
                {
                    paths[name] = theirs;
                    AnotherReplicaAddsFirst = null;
                }

                if (paths.ContainsKey(name))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"status":"error","error":"path already exists"}"""),
                    };
                }

                paths[name] = JsonElement.Parse(body).GetProperty("source").GetString()!;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (path.Contains("/config/paths/delete/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(paths.Remove(name) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }

            if (path.Contains("/config/paths/get/", StringComparison.Ordinal))
            {
                return paths.TryGetValue(name, out var source)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { name, source = Redacted(source), sourceOnDemand = true })),
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path.Contains("/paths/get/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { name, ready = true })),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static string Redacted(string source) =>
            Credentials().Replace(source, "://<redacted>:<redacted>@");
    }

    private sealed class Roster
    {
        private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
        private ClusterMemberStatus[] members = [];

        public Roster() => status.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new ClusterStatusRead { ReadAt = DateTimeOffset.UnixEpoch, Members = members }));

        public IClusterStatus Status => status;

        public void Is(params ClusterMemberStatus[] rows) => members = rows;

        public void CannotBeRead() =>
            status.ReadAsync(Arg.Any<CancellationToken>())
                .Returns<Task<ClusterStatusRead>>(_ => throw new TimeoutException("the database did not answer"));
    }

    [GeneratedRegex("://[^/@]+@")]
    private static partial Regex Credentials();

    private static string ExpectedPath => MediaPlanePathNames.For(Instance, Camera);

    private static MediaPlaneSettings Settings(string? ingestAddress, bool servesIngest = true) => new()
    {
        ControlAddress = new Uri("http://plane.invalid:9997/"),
        SignallingAddress = new Uri("http://plane.invalid:8889/"),
        Username = "reeve",
        Password = "plane-password",
        IngestAddress = ingestAddress is null ? null : new Uri(ingestAddress),
        IngestSecret = servesIngest ? IngestSecret : null,
    };

    private static ClusterMemberStatus Member(
        string replicaId, string? advertises, string state = "active", bool leaseValid = true, bool servesIngest = true)
    {
        var section = new MediaPlaneIngestStatusSection(FixedMediaPlaneSettings.Of(Settings(advertises, servesIngest)))
            .CollectAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        return ReplicaRunningTests.Member(replicaId, state, leaseValid) with
        {
            Sections =
            [
                new ClusterStatusSection
                {
                    Name = section.Name,
                    Values = JsonSerializer.SerializeToElement(section.Values),
                    Age = TimeSpan.FromSeconds(3),
                },
            ],
        };
    }

    internal static MediaPlaneIngestPeers NoPeers()
    {
        var roster = new Roster();
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("backend-0");
        return new MediaPlaneIngestPeers(roster.Status, identity, TimeProvider.System, NullLogger<MediaPlaneIngestPeers>.Instance);
    }

    private static CameraPlaneIngest HostNegotiated => CameraPlaneIngest.HostNegotiated;

    private static MediaPlaneCameraPaths Replica(SharedPlane plane, Roster roster, string replicaId, string ingestAddress)
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(Camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(HostNegotiated));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);

        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(replicaId);

        var settings = FixedMediaPlaneSettings.Of(Settings(ingestAddress));
        return new MediaPlaneCameraPaths(
            manager,
            new MediaMtxControlClient(
                new HttpClient(plane),
                settings,
                new MediaPlaneAddRefusals(TimeProvider.System),
                new MediaPlaneUnreadyPaths(new StepClock()),
                new MediaPlaneRegisteredCredentials(),
                NullLogger<MediaMtxControlClient>.Instance),
            settings,
            new MediaPlaneIngestPeers(roster.Status, identity, TimeProvider.System, NullLogger<MediaPlaneIngestPeers>.Instance),
            NullLogger<MediaPlaneCameraPaths>.Instance);
    }

    private static Task<string?> View(MediaPlaneCameraPaths replica, CameraPlaneIngest? declared = null) =>
        replica.EnsureAsync(Instance, Camera, declared ?? HostNegotiated, CancellationToken.None);

    private static bool PullsFrom(string? held, string ingestAddress) =>
        held is not null && new Uri(held).Authority == new Uri(ingestAddress).Authority;

    [Fact]
    public async Task A_path_a_running_peer_pulls_from_itself_is_left_alone()
    {
        var plane = new SharedPlane();
        var roster = new Roster();
        roster.Is(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        var a = Replica(plane, roster, "backend-0", AddressOfA);
        var b = Replica(plane, roster, "backend-1", AddressOfB);

        await View(a);
        var path = await View(b);

        path.Should().Be(ExpectedPath);
        PullsFrom(plane.Holding(ExpectedPath), AddressOfA).Should().BeTrue();
        plane.Count("delete").Should().Be(0);
        plane.Count("add").Should().Be(1);
    }

    [Fact]
    public async Task A_viewer_whose_requests_alternate_between_two_replicas_registers_the_path_once()
    {
        var plane = new SharedPlane();
        var roster = new Roster();
        roster.Is(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        var a = Replica(plane, roster, "backend-0", AddressOfA);
        var b = Replica(plane, roster, "backend-1", AddressOfB);

        for (var request = 0; request < 6; request++)
        {
            (await View(request % 2 == 0 ? b : a)).Should().Be(ExpectedPath);
        }

        PullsFrom(plane.Holding(ExpectedPath), AddressOfB).Should().BeTrue();
        plane.Count("delete").Should().Be(0);
        plane.Count("add").Should().Be(1);
    }

    [Fact]
    public async Task A_replica_that_loses_the_race_to_add_keeps_the_winning_peers_registration()
    {
        var roster = new Roster();
        roster.Is(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        var elsewhere = new SharedPlane();
        await View(Replica(elsewhere, roster, "backend-0", AddressOfA));
        var winning = elsewhere.Holding(ExpectedPath);
        var plane = new SharedPlane { AnotherReplicaAddsFirst = winning };

        var path = await View(Replica(plane, roster, "backend-1", AddressOfB));

        path.Should().Be(ExpectedPath);
        plane.Holding(ExpectedPath).Should().Be(winning);
        plane.Count("delete").Should().Be(0);
    }

    public static TheoryData<string, ClusterMemberStatus?> PeersThatDoNotServeTheHeldAddress => new()
    {
        { "draining", Member("backend-0", AddressOfA, state: "draining") },
        { "lease ended", Member("backend-0", AddressOfA, leaseValid: false) },
        { "restarted at another address", Member("backend-0", "http://10.1.2.17:8080/") },
        { "serving no ingest", Member("backend-0", AddressOfA, servesIngest: false) },
        { "absent from the roster", null },
    };

    [Theory]
    [MemberData(nameof(PeersThatDoNotServeTheHeldAddress))]
    public async Task A_path_pulled_from_an_address_no_running_replica_serves_is_taken_over(
        string peer, ClusterMemberStatus? row)
    {
        var plane = new SharedPlane();
        var roster = new Roster();
        roster.Is(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        await View(Replica(plane, roster, "backend-0", AddressOfA));
        roster.Is([.. new[] { row, Member("backend-1", AddressOfB) }.OfType<ClusterMemberStatus>()]);

        var path = await View(Replica(plane, roster, "backend-1", AddressOfB));

        path.Should().Be(ExpectedPath, peer);
        PullsFrom(plane.Holding(ExpectedPath), AddressOfB).Should().BeTrue(peer);
        plane.Count("delete").Should().Be(1, peer);
    }

    [Fact]
    public async Task A_replica_that_cannot_read_the_roster_takes_the_path()
    {
        var plane = new SharedPlane();
        var roster = new Roster();
        roster.Is(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        await View(Replica(plane, roster, "backend-0", AddressOfA));
        roster.CannotBeRead();

        await View(Replica(plane, roster, "backend-1", AddressOfB));

        PullsFrom(plane.Holding(ExpectedPath), AddressOfB).Should().BeTrue();
    }

    [Fact]
    public async Task A_camera_that_now_declares_an_address_of_its_own_replaces_a_peers_ingest()
    {
        var plane = new SharedPlane();
        var roster = new Roster();
        roster.Is(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        await View(Replica(plane, roster, "backend-0", AddressOfA));

        await View(
            Replica(plane, roster, "backend-1", AddressOfB),
            CameraPlaneIngest.Pull(new Uri("rtsp://192.0.2.10:554/stream"), "viewer", "a-camera-password"));

        plane.Holding(ExpectedPath).Should().StartWith("rtsp://");
    }
}
