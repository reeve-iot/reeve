using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

internal static class BabyMonitorTestSeed
{
    public static async Task<string> MintScopedPatAsync(this ReeveApiFactory factory, HttpClient client, string[] permissionCodes, Guid[] deviceIds)
    {
        var request = new CreatePersonalAccessTokenRequest($"bm-test-{Guid.NewGuid():N}", null,
            new PatScopePayload(permissionCodes, new PatDeviceFilterPayload("devices", DeviceIds: deviceIds)));
        var response = await client.PostAsJsonAsync("/api/users/me/tokens", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>())!.Token;
    }

    public static async Task<Guid> CreateCameraAsync(this ReeveApiFactory factory)
    {
        var plugin = await factory.CreateRunningPluginInstanceAsync("fake-camera", "Cameras", new Fixtures.FakeCameraPlugin());
        return await factory.CreateLogicalDeviceAsync(DeviceTypes.Camera, "Nursery", null, plugin, $"cam-{Guid.NewGuid():N}");
    }

    public static async Task<Guid> CreateProfileAsync(this ReeveApiFactory factory, Guid managerId, Guid cameraId,
        IReadOnlyCollection<Guid> memberIds, IReadOnlyCollection<string>? soundClasses = null, string sensitivity = "medium", bool motionEnabled = false, int motionMinSeconds = 20)
    {
        using var client = factory.CreateClient();
        TestAuthHandler.UserId = managerId;
        var request = new BabyMonitorProfileRequest($"Baby monitor {Guid.NewGuid():N}", cameraId, soundClasses ?? ["crying"], sensitivity,
            null, motionEnabled, motionMinSeconds, 3, null, memberIds);
        var response = await client.PostAsJsonAsync("/api/baby-monitor/profiles", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<BabyMonitorProfileResponse>())!.Id;
    }

    public static async Task BeatCameraMotionAsync(this ReeveApiFactory factory, Guid cameraId)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ICameraMotionGate>()
            .OnHeartbeatAsync(cameraId, DeviceTypes.Camera, null, CancellationToken.None);
    }

    public static IAsyncDisposable KeepCameraMovingAsync(this ReeveApiFactory factory, Guid cameraId)
    {
        var stop = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(CameraMotionReporting.RepeatEvery);
            try
            {
                do { await factory.BeatCameraMotionAsync(cameraId); } while (await timer.WaitForNextTickAsync(stop.Token));
            }
            catch (OperationCanceledException) { }
        });
        return new MotionLoop(stop, loop);
    }

    private sealed class MotionLoop(CancellationTokenSource stop, Task loop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await loop;
            stop.Dispose();
        }
    }

    public static async Task SetCameraOfflineAsync(this ReeveApiFactory factory, Guid cameraId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == cameraId);
        device.RecordSourceHealth(device.Sources.Single().Id, SourceHealth.Offline, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    public static async Task SetCameraOnlineAsync(this ReeveApiFactory factory, Guid cameraId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == cameraId);
        device.RecordSourceHealth(device.Sources.Single().Id, SourceHealth.Online, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    public static async Task DisableCameraPluginAsync(this ReeveApiFactory factory, Guid cameraId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == cameraId);
        var instance = await db.PluginInstances.SingleAsync(item => item.Id == device.Sources.Single().PluginInstanceId);
        factory.UnregisterOnboardingProviderForTests(instance.Id);
        instance.SetEnabled(false, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    public static async Task RetireCameraAsync(this ReeveApiFactory factory, Guid cameraId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var camera = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == cameraId);
        var result = LogicalDevice.RehomeSource(camera, camera.Sources.Single().Id, DeviceTypes.Sensor, null, Guid.NewGuid(), camera.UpdatedAtUtc.AddSeconds(1));
        db.LogicalDevices.Add(result.Target);
        await db.SaveChangesAsync();
        var follower = ActivatorUtilities.CreateInstance<Reeve.Infrastructure.BabyMonitor.BabyMonitorModelFindings>(scope.ServiceProvider);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await follower.HandleAsync(new DeviceModelChanged(cameraId, new ModelChangeCause.Settle()), new Delivery(db), CancellationToken.None);
        await transaction.CommitAsync();
    }

    public static async Task HideAsync(this ReeveApiFactory factory, Guid userId, Guid deviceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        await factory.AwaitAppliedAsync();
    }

    public static async Task AddTimeWindowAsync(this ReeveApiFactory factory, Guid userId, Guid deviceId, DayOfWeek dayOfWeek = DayOfWeek.Monday)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(Guid.NewGuid(), userId, deviceId,
            dayOfWeek, new TimeOnly(0, 0), new TimeOnly(23, 59)));
        await db.SaveChangesAsync();
        await factory.AwaitAppliedAsync();
    }

    public static async Task DisableUserAsync(this ReeveApiFactory factory, Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Users.SingleAsync(user => user.Id == userId)).SetStatus(UserStatus.Disabled);
        await db.SaveChangesAsync();
        await factory.AwaitAppliedAsync();
    }

    public static async Task<BabyMonitorSessionResponse> StartSessionAsync(this HttpClient client, Guid userId, Guid profileId, string installationId)
    {
        TestAuthHandler.UserId = userId;
        var response = await client.PostAsJsonAsync($"/api/baby-monitor/profiles/{profileId}/sessions", new BabyMonitorStartSessionRequest(installationId));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<BabyMonitorSessionResponse>())!;
    }

    public static async Task<HttpStatusCode> HeartbeatAsync(this HttpClient client, Guid userId, Guid profileId, Guid sessionId)
    {
        TestAuthHandler.UserId = userId;
        using var response = await client.PutAsync($"/api/baby-monitor/profiles/{profileId}/sessions/{sessionId}/heartbeat", null);
        return response.StatusCode;
    }

    public static async Task<BabyMonitorStateResponse> GetStateAsync(this HttpClient client, Guid userId, Guid profileId)
    {
        TestAuthHandler.UserId = userId;
        var response = await client.GetAsync($"/api/baby-monitor/profiles/{profileId}/state");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<BabyMonitorStateResponse>())!;
    }

    public static async Task<string?> ErrorCodeAsync(this HttpResponseMessage response)
    {
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("errorCode").GetString();
    }

    public static async Task WaitForEvaluatorToAdvanceAsync(this HttpClient client, Guid userId, Guid profileId, TimeSpan by)
    {
        var first = (await client.GetStateAsync(userId, profileId)).EvaluatorLastCommittedAtUtc;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var committed = (await client.GetStateAsync(userId, profileId)).EvaluatorLastCommittedAtUtc;
            if (first is { } start && committed is { } now && now - start >= by) return;
            if (first is null && committed is not null) first = committed;
            await Task.Delay(200, timeout.Token);
        }
    }

    public static Task PublishCryingAsync(this IServiceProvider services, Guid cameraId)
    {
        var snapshot = new DeviceEventSnapshot(cameraId, DeviceEventTypeTokens.CameraSoundDetected,
            new DeviceEventPayload(Confidence: .9) { SoundClass = "crying", EventId = Guid.NewGuid().ToString("N") },
            DateTimeOffset.UtcNow, "{\"sound\":\"crying\"}");
        return services.GetRequiredService<InfrastructureDeviceEventFeed>().PublishAsync(snapshot, CancellationToken.None);
    }

    private sealed class Delivery(ReeveDbContext database) : IEventContext
    {
        public ReeveDbContext Database => database;

        public void AfterCommit(Func<CancellationToken, Task> action) =>
            throw new NotSupportedException("A model change follower has nothing to run after its commit.");
    }
}
