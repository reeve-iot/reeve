#pragma warning disable CS0618 // ISystemClock used for parity with ReeveApiFactory
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.MultiReplicaAuthorization;

[Collection("IntegrationTests")]
public sealed class DeviceAccessRevocationCrossReplicaApiTests : IAsyncLifetime
{
    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private TotpReplicaApiFactory[] replicas = null!;
    private Guid userId;
    private Guid deviceId;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        replicas = [new TotpReplicaApiFactory(fixture, sharedEncryptor: null), new TotpReplicaApiFactory(fixture, sharedEncryptor: null)];
        foreach (var replica in replicas)
        {
            await replica.Services.WaitUntilServingAsync();
        }

        (userId, _) = await replicas[0].SeedTestUserWithPasswordAsync(
            $"xrep-authz-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "XrepAuthzPass!123");
        TestAuthHandler.UserId = userId;

        using var scope = replicas[0].Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>().UtcNow;
        var source = new DeviceSource(SeedIds.SystemPluginInstanceId, $"xrep-authz-{Guid.NewGuid():N}", "Sensor", "1.0.0", now);
        deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "Revocation Meter", null, source, now));
        db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "sensor.power", "Power", false, "W"));
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        foreach (var replica in replicas)
        {
            try { await replica.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        }

        await fixture.DisposeAsync();
    }

    [Fact]
    public async Task A_hidden_override_saved_outside_a_request_reaches_the_other_replicas_checks_and_audience_after_its_pass()
    {
        var provider = replicas[1].Services.GetRequiredService<IDeviceViewerSnapshotProvider>();
        using var client = replicas[1].CreateClient();
        await EventuallyAsync(async () => provider.TryGetViewers(deviceId)?.UserIds.Contains(userId) == true
            && (await AnalyticsDeviceIdsAsync(client)).Contains(deviceId)
            && (await AvailableMeterDeviceIdsAsync(client)).Contains(deviceId));

        await HideDeviceAsync();

        await EventuallyAsync(async () => provider.TryGetViewers(deviceId)?.UserIds.Contains(userId) == false
            && !(await AnalyticsDeviceIdsAsync(client)).Contains(deviceId)
            && !(await AvailableMeterDeviceIdsAsync(client)).Contains(deviceId));
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            while (!await condition()) await Task.Delay(TimeSpan.FromMilliseconds(100), bound.Token);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            throw new TimeoutException("The replica access state did not converge before the wait expired.");
        }
    }

    private async Task HideDeviceAsync()
    {
        using var scope = replicas[0].Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DeviceAccessOverrides.Add(new DeviceAccessOverride(
            userId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    private static async Task<IReadOnlyCollection<Guid>> AnalyticsDeviceIdsAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/analytics/properties");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Analytics properties returned {(int)response.StatusCode} ({response.StatusCode}).");
        var properties = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<NumericDevicePropertyResponse>>();
        return properties!.Select(p => p.LogicalDeviceId).ToArray();
    }

    private static async Task<IReadOnlyCollection<Guid>> AvailableMeterDeviceIdsAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/utility/meters/available-properties");
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Available meter properties returned {(int)response.StatusCode} ({response.StatusCode}).");
        var properties = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<AvailableMeterPropertyResponse>>();
        return properties!.Select(p => p.DeviceId).ToArray();
    }
}
