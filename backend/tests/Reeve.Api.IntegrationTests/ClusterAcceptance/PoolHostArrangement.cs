using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class PoolHostArrangement
{
    public const string PluginTypeId = "pool-fixture";

    public const string DeviceSourceId = "fixture-1";

    private const string ReleaseVersion = "1.0.0";

    private const string AcknowledgedAnomaly = "unsigned_install";

    private readonly ClusterAcceptanceFactory factory;
    private readonly ProbeFile probe = new();
    private readonly List<ConnectedPoolProcess> processes = [];
    private readonly List<Guid> instances = [];
    private readonly List<string> pools = [];
    private readonly HashSet<FencedReplica> stopped = [];
    private bool installed;

    private PoolHostArrangement(ClusterAcceptanceFactory factory, FencedReplica b, FencedReplica c, PoolReplicaBridge bridgeB, PoolReplicaBridge bridgeC)
    {
        this.factory = factory;
        B = b;
        C = c;
        BridgeB = bridgeB;
        BridgeC = bridgeC;
    }

    public FencedReplica B { get; }

    public FencedReplica C { get; }

    public PoolReplicaBridge BridgeB { get; }

    public PoolReplicaBridge BridgeC { get; }

    public ProbeFile Probe => probe;

    public static async Task<PoolHostArrangement> StartAsync(ClusterAcceptanceFactory factory, string name)
    {
        await factory.ResetDatabaseAsync();
        await factory.AssertAllServingAsync(Waits.Deferred);
        await AcceptanceSupport.AdministratorAsync(factory, name);
        var settings = new Dictionary<string, string>
        {
            ["Plugins:InstanceSweepInterval"] = PoolHostBounds.InstanceSweep.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
        };
        FencedReplica? b = null;
        FencedReplica? c = null;
        PoolReplicaBridge? bridgeB = null;
        try
        {
            b = await factory.StartReplicaAsync($"{name}-b", settings: settings);
            c = await factory.StartReplicaAsync($"{name}-c", settings: settings);
            bridgeB = await PoolReplicaBridge.StartAsync(b.Server);
            var bridgeC = await PoolReplicaBridge.StartAsync(c.Server);
            return new PoolHostArrangement(factory, b, c, bridgeB, bridgeC);
        }
        catch
        {
            if (bridgeB is not null)
            {
                await bridgeB.DisposeAsync();
            }

            if (c is not null)
            {
                await factory.StopReplicaAsync(c);
            }

            if (b is not null)
            {
                await factory.StopReplicaAsync(b);
            }

            throw;
        }
    }

    public async Task InstallAsync()
    {
        var dll = await File.ReadAllBytesAsync(PoolFixtureManifest.DllPath);
        var sha256 = Convert.ToHexString(SHA256.HashData(dll)).ToLowerInvariant();
        var repositoryId = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.PluginRepositories.Add(new PluginRepository(
                repositoryId, "octocat/pool-fixture", "Pool fixture repo", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, ReleaseVersion, now,
                PoolFixtureManifest.Json(PluginTypeId, ReleaseVersion, sha256),
                $"https://github.com/octocat/pool-fixture/releases/download/v{ReleaseVersion}/{PoolFixtureManifest.DllAssetName}",
                sha256, isYanked: false, now));
            await db.SaveChangesAsync();
        }

        factory.GitHubHttpResponder = (request, _) => Task.FromResult(ArtifactOf(request, dll));
        installed = true;
        using var client = factory.CreateClient();
        var install = await Within(
            client.PostAsJsonAsync(
                $"/api/plugins/repositories/{repositoryId}/install",
                new InstallPluginFromRepositoryRequest(ReleaseVersion, "Pool fixture", IsEnabled: false, AcknowledgedAnomalies: [AcknowledgedAnomaly])),
            PoolHostBounds.Rest,
            "the install answers");
        install.StatusCode.Should().Be(HttpStatusCode.Created, await install.Content.ReadAsStringAsync());
        foreach (var replica in new[] { B, C })
        {
            await Waits.UntilAsync(
                () => replica.Services.GetRequiredService<PluginRegistry>().IsLoaded(PluginTypeId),
                $"the install reaches replica {replica.ReplicaId}",
                PoolHostBounds.Convergence);
        }
    }

    public async Task<HostedPool> CreatePoolAsync()
    {
        var poolId = PoolDial.NewPoolId();
        pools.Add(poolId);
        var response = await Within(
            B.Client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Pool host fact", RequiredProcesses: 0)),
            PoolHostBounds.Rest,
            "the pool is created");
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = await response.Content.ReadFromJsonAsync<PluginPoolCreatedResponse>();
        return new HostedPool(poolId, created!.Token);
    }

    public ConnectedPoolProcess StartProcess(PoolReplicaBridge bridge, HostedPool pool)
    {
        var process = ConnectedPoolProcess.Start(new Dictionary<string, string>
        {
            [ConnectedPoolProcess.PoolIdVariable] = pool.Id,
            [ConnectedPoolProcess.UrlVariable] = bridge.Address.ToString(),
            [ConnectedPoolProcess.TokenVariable] = pool.Token,
        });
        processes.Add(process);
        return process;
    }

    public async Task WaitAdmittedAsync(FencedReplica host, ConnectedPoolProcess process, HostedPool pool, TimeSpan bound)
    {
        var published = host.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(pool.Id, CancellationToken.None);
        await Task.WhenAll(
            process.WaitForErrorAsync("accepted the handshake", bound: bound),
            Within(published, bound, $"replica {host.ReplicaId} publishes the pool {pool.Id}"));
    }

    public async Task AssignAsync(FencedReplica at, HostedPool pool)
    {
        var response = await Within(
            at.Client.PutAsync($"/api/plugins/pools/{pool.Id}/types/{PluginTypeId}", null),
            PoolHostBounds.Rest,
            "the type is assigned to the pool");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public async Task WaitAssignedEverywhereAsync(HostedPool pool)
    {
        foreach (var host in new[] { factory.Services, B.Services, C.Services })
        {
            await Waits.UntilAsync(
                () => host.GetRequiredService<PluginRegistry>().Find(PluginTypeId) is PooledPluginFactory pooled && pooled.AssignedPool == pool.Id,
                $"a replica reads the type {PluginTypeId} as assigned to {pool.Id}",
                PoolHostBounds.Convergence);
        }
    }

    public async Task<Guid> CreateInstanceAsync(bool enabled)
    {
        var response = await Within(
            B.Client.PostAsJsonAsync(
                "/api/plugins/instances",
                new CreatePluginInstanceRequest(PluginTypeId, "Pool fixture instance", enabled, new Dictionary<string, string> { ["probe"] = probe.Path })),
            PoolHostBounds.Rest,
            "the instance is created");
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instances.Add(created!.Id);
        return created.Id;
    }

    public async Task<Guid> SeedDeviceAsync(Guid instanceId)
    {
        var deviceId = await factory.CreateLogicalDeviceAsync("Light", "Pool fixture device", null, instanceId, DeviceSourceId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "echo", "Echo", true, null));
            await db.SaveChangesAsync();
        }

        await factory.AwaitAppliedAsync(B.Services);
        await factory.AwaitAppliedAsync(C.Services);
        return deviceId;
    }

    public Task<HttpResponseMessage> SendEchoAsync(FencedReplica at, Guid deviceId) =>
        Within(
            at.Client.PostAsJsonAsync(
                $"/api/devices/{deviceId}/raw-properties",
                new RawPropertyWriteRequest(new Dictionary<string, JsonElement> { ["echo"] = JsonSerializer.SerializeToElement("ping") })),
            PoolHostBounds.Rest,
            "the device command is answered");

    public async Task<PluginPoolResponse> PoolOfAsync(FencedReplica at, string poolId)
    {
        var listed = await Within(at.Client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools"), PoolHostBounds.Rest, "the pools are listed");
        return listed!.Single(pool => pool.Id == poolId);
    }

    public async Task<(SourceHealth Health, bool OfflineByHost, DeviceAvailability Availability)> SourceOfAsync(Guid deviceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var device = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices.AsNoTracking()
            .Include(item => item.Sources)
            .SingleAsync(item => item.Id == deviceId);
        var source = device.Sources.Single();
        return (source.Health, source.OfflineByHost, device.Availability);
    }

    public async Task StopAsync(FencedReplica replica)
    {
        if (stopped.Add(replica))
        {
            await factory.StopReplicaAsync(replica);
        }
    }

    public static IPluginInstanceManager ManagerOf(IServiceProvider host) => host.GetRequiredService<IPluginInstanceManager>();

    public static async Task Within(Task task, TimeSpan bound, string because)
    {
        try
        {
            await task.WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Not within {bound.TotalSeconds:0} s: {because}.");
        }
    }

    public static async Task<T> Within<T>(Task<T> task, TimeSpan bound, string because)
    {
        try
        {
            return await task.WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Not within {bound.TotalSeconds:0} s: {because}.");
        }
    }

    public async Task FinishAsync(Exception? historyFailure)
    {
        Exception? cleanupFailure = null;
        try
        {
            using var client = factory.CreateClient();
            foreach (var instanceId in instances)
            {
                (await Within(client.DeleteAsync($"/api/plugins/instances/{instanceId}"), PoolHostBounds.Rest, "the instance is deleted"))
                    .IsSuccessStatusCode.Should().BeTrue("the instance is deleted so the type can be uninstalled");
            }

            foreach (var process in processes)
            {
                await process.DisposeAsync();
            }

            if (installed)
            {
                var uninstall = await Within(client.DeleteAsync($"/api/plugins/types/{PluginTypeId}"), PoolHostBounds.Rest, "the type is uninstalled");
                uninstall.StatusCode.Should().Be(HttpStatusCode.NoContent, await uninstall.Content.ReadAsStringAsync());
            }

            foreach (var poolId in pools)
            {
                var delete = await Within(client.DeleteAsync($"/api/plugins/pools/{poolId}"), PoolHostBounds.Rest, "the pool is deleted");
                delete.StatusCode.Should().Be(HttpStatusCode.NoContent, await delete.Content.ReadAsStringAsync());
            }
        }
        catch (Exception exception)
        {
            cleanupFailure = exception;
        }
        finally
        {
            foreach (var process in processes)
            {
                await process.DisposeAsync();
            }

            await BridgeB.DisposeAsync();
            await BridgeC.DisposeAsync();
            await StopAsync(C);
            await StopAsync(B);
            probe.Dispose();
        }

        var failure = historyFailure ?? cleanupFailure;
        await factory.RestoreFleetAsync(failure);
        if (historyFailure is null && cleanupFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }
    }

    private static HttpResponseMessage ArtifactOf(HttpRequestMessage request, byte[] dll)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(dll),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return response;
    }

    internal sealed record HostedPool(string Id, string Token);
}
