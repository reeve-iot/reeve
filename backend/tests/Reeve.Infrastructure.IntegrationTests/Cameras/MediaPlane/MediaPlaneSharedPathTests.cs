using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.MediaPlane;

public sealed class MediaPlaneSharedPathTests(MediaMtxFixture plane) : IClassFixture<MediaMtxFixture>
{
    private const string AddressOfA = "http://10.1.1.155:8080/";
    private const string AddressOfB = "http://10.1.3.235:8080/";
    private const string IngestSecret = "an-ingest-secret-the-replicas-share";

    public interface IPlanePlugin : IReevePlugin, ICameraPlaneIngestSource;

    private MediaPlaneSettings Settings(string ingestAddress) => new()
    {
        ControlAddress = plane.ControlAddress,
        SignallingAddress = plane.SignallingAddress,
        Username = MediaMtxFixture.ControlUser,
        Password = MediaMtxFixture.ControlPassword,
        IngestAddress = new Uri(ingestAddress),
        IngestSecret = IngestSecret,
    };

    private ClusterMemberStatus Member(string replicaId, string advertises, string state = "active")
    {
        var section = new MediaPlaneIngestStatusSection(new FixedMediaPlaneSettings(Settings(advertises)))
            .CollectAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        return new ClusterMemberStatus
        {
            ReplicaId = replicaId,
            Epoch = 1,
            State = state,
            LeaseExpiresAt = DateTimeOffset.UnixEpoch,
            LeaseValid = true,
            AppliedSeq = 0,
            ServingSince = null,
            Version = "test",
            Protocol = 1,
            Sections =
            [
                new ClusterStatusSection
                {
                    Name = section.Name,
                    Values = JsonSerializer.SerializeToElement(section.Values),
                    Age = TimeSpan.FromSeconds(3),
                },
            ],
            Fences = [],
        };
    }

    private MediaPlaneCameraPaths Replica(Guid instance, string camera, IClusterStatus roster, string replicaId, string ingestAddress)
    {
        var plugin = Substitute.For<IPlanePlugin>();
        plugin.GetPlaneIngestAsync(camera, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraPlaneIngest?>(CameraPlaneIngest.HostNegotiated));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(instance).Returns(plugin);
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(replicaId);

        var settings = new FixedMediaPlaneSettings(Settings(ingestAddress));
        return new MediaPlaneCameraPaths(
            manager,
            new MediaMtxControlClient(
                new HttpClient(),
                settings,
                new MediaPlaneAddRefusals(TimeProvider.System),
                new MediaPlaneUnreadyPaths(TimeProvider.System),
                new MediaPlaneRegisteredCredentials(),
                NullLogger<MediaMtxControlClient>.Instance),
            settings,
            new MediaPlaneIngestPeers(roster, identity, TimeProvider.System, NullLogger<MediaPlaneIngestPeers>.Instance),
            NullLogger<MediaPlaneCameraPaths>.Instance);
    }

    private static IClusterStatus RosterOf(params ClusterMemberStatus[] members)
    {
        var roster = Substitute.For<IClusterStatus>();
        roster.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ClusterStatusRead { ReadAt = DateTimeOffset.UtcNow, Members = members }));
        return roster;
    }

    private async Task<string> HeldHostAsync(string path)
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri(plane.ControlAddress, $"v3/config/paths/get/{Uri.EscapeDataString(path)}"));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{MediaMtxFixture.ControlUser}:{MediaMtxFixture.ControlPassword}")));
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var source = JsonElement.Parse(await response.Content.ReadAsStringAsync()).GetProperty("source").GetString()!;
        var authority = source[(source.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0];
        return authority[(authority.LastIndexOf('@') + 1)..];
    }

    [Fact]
    public async Task Viewer_requests_spread_over_two_running_replicas_leave_the_first_registration_on_the_plane()
    {
        var instance = Guid.NewGuid();
        const string camera = "front-door";
        var roster = RosterOf(Member("backend-0", AddressOfA), Member("backend-1", AddressOfB));
        var a = Replica(instance, camera, roster, "backend-0", AddressOfA);
        var b = Replica(instance, camera, roster, "backend-1", AddressOfB);

        var path = await a.EnsureAsync(instance, camera, CameraPlaneIngest.HostNegotiated, CancellationToken.None);
        var held = new List<string>();
        foreach (var replica in new[] { b, a, b, a, b })
        {
            (await replica.EnsureAsync(instance, camera, CameraPlaneIngest.HostNegotiated, CancellationToken.None))
                .Should().Be(path);
            held.Add(await HeldHostAsync(path!));
        }

        held.Should().AllBe(new Uri(AddressOfA).Authority);
    }

    [Fact]
    public async Task A_path_pulled_from_a_replica_that_is_draining_moves_to_the_replica_a_viewer_reached()
    {
        var instance = Guid.NewGuid();
        const string camera = "garden";
        var path = await Replica(instance, camera, RosterOf(), "backend-0", AddressOfA)
            .EnsureAsync(instance, camera, CameraPlaneIngest.HostNegotiated, CancellationToken.None);
        var roster = RosterOf(Member("backend-0", AddressOfA, state: "draining"), Member("backend-1", AddressOfB));

        (await Replica(instance, camera, roster, "backend-1", AddressOfB)
                .EnsureAsync(instance, camera, CameraPlaneIngest.HostNegotiated, CancellationToken.None))
            .Should().Be(path);

        (await HeldHostAsync(path!)).Should().Be(new Uri(AddressOfB).Authority);
    }
}
