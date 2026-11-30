using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.Fixtures;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class CameraStreamTrackingTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<Guid> registeredPlugins = [];
    private FakeCameraWorkload workload = null!;

    public async ValueTask InitializeAsync() => workload = await FakeCameraWorkload.StartAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var instanceId in registeredPlugins)
        {
            factory.UnregisterOnboardingProviderForTests(instanceId);
        }

        TestAuthHandler.UserId = defaultUserId;
        await workload.DisposeAsync();
    }

    [Fact]
    public async Task A_running_camera_stream_is_tracked_by_the_cluster_connections_and_ends_when_they_are_aborted()
    {
        var camera = await ArrangeCameraAsync();
        var connections = factory.Services.GetRequiredService<ClusterConnections>();
        var before = connections.Count;
        using var client = factory.CreateClient();
        using var viewer = new CancellationTokenSource(Wait);

        using var response = await client.GetAsync(
            $"api/devices/{camera}/camera/stream.mp4", HttpCompletionOption.ResponseHeadersRead, viewer.Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var body = await response.Content.ReadAsStreamAsync(viewer.Token);
        await body.ReadExactlyAsync(new byte[8], viewer.Token);

        connections.Count.Should().Be(before + 1, "the stream is held open past the request, so the fence has to be able to abort it");

        connections.AbortAll().Should().BePositive();

        var drain = async () =>
        {
            var buffer = new byte[4096];
            while (await body.ReadAsync(buffer, viewer.Token) > 0)
            {
            }
        };
        await drain.Should().ThrowAsync<Exception>("an aborted response never ends as a complete one");
        viewer.IsCancellationRequested.Should().BeFalse("the viewer did not leave: the connection was aborted under it");
        await UntilAsync(() => workload.OpenStreams == 0 && connections.Count == before);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Wait);
        while (!condition())
        {
            await Task.Delay(20, bound.Token);
        }
    }

    private async Task<Guid> ArrangeCameraAsync()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"camera-viewer-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var plugin = new FakeCameraPlugin
        {
            Origin = new CameraMediaOrigin(workload.BaseUri, "/api/frame.jpeg", "/api/stream.mp4"),
        };
        var instanceId = await factory.CreateRunningPluginInstanceAsync("fake-camera", "Fake Camera", plugin);
        registeredPlugins.Add(instanceId);
        return await factory.CreateLogicalDeviceAsync("Camera", "Front Door", null, instanceId, "camera-1");
    }
}
