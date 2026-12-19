using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.Infrastructure.Workloads.Gateway;

using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class PoolHostArrangement
{
    public const string PluginTypeId = PoolFixtureManifest.ExportedTypeId;

    public const string RemoteTypeId = PoolFixtureManifest.RemoteTypeId;

    public const string FiringTriggerTypeId = "pool-fixture.firing-trigger";

    public const string DeviceSourceId = "fixture-1";

    private const string ReleaseVersion = "1.0.0";

    private const string AcknowledgedAnomaly = "unsigned_install";

    private readonly ClusterAcceptanceFactory factory;
    private readonly ProbeFile probe = new();
    private readonly List<ConnectedPoolProcess> processes = [];
    private readonly Dictionary<string, IAsyncDisposable> silos = [];
    private readonly List<Guid> instances = [];
    private readonly List<string> pools = [];
    private readonly HashSet<FencedReplica> stopped = [];
    private readonly List<string> installedTypes = [];

    private readonly string name;
    private readonly Action<IServiceCollection>? servicesAtC;
    private readonly IReadOnlyDictionary<string, string> settings;

    private PoolHostArrangement(
        ClusterAcceptanceFactory factory, string name, Action<IServiceCollection>? servicesAtC, IReadOnlyDictionary<string, string> settings,
        FencedReplica b, FencedReplica c, PoolReplicaBridge bridgeB, PoolReplicaBridge bridgeC)
    {
        this.factory = factory;
        this.name = name;
        this.servicesAtC = servicesAtC;
        this.settings = settings;
        B = b;
        C = c;
        BridgeB = bridgeB;
        BridgeC = bridgeC;
    }

    public FencedReplica B { get; }

    public FencedReplica C { get; private set; }

    public PoolReplicaBridge BridgeB { get; }

    public PoolReplicaBridge BridgeC { get; private set; }

    public ProbeFile Probe => probe;

    public static async Task<PoolHostArrangement> StartAsync(
        ClusterAcceptanceFactory factory, string name, Action<IServiceCollection>? servicesAtB = null, Action<IServiceCollection>? servicesAtC = null)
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
            b = await factory.StartReplicaAsync($"{name}-b", Quickly(servicesAtB), settings);
            c = await factory.StartReplicaAsync($"{name}-c", Quickly(servicesAtC), settings);
            bridgeB = await PoolReplicaBridge.StartAsync(b.Server);
            var bridgeC = await PoolReplicaBridge.StartAsync(c.Server);
            return new PoolHostArrangement(factory, name, servicesAtC, settings, b, c, bridgeB, bridgeC);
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

    private static Action<IServiceCollection> Quickly(Action<IServiceCollection>? configure) => services =>
    {
        services.AddSingleton(Reeve.Infrastructure.Plugins.Pools.Clients.PoolClientSettings.Default with
        {
            RetryDelay = TimeSpan.FromMilliseconds(250),
            MaxRetryDelay = TimeSpan.FromMilliseconds(250),
            GatewayRefresh = TimeSpan.FromMilliseconds(250),
        });
        configure?.Invoke(services);
    };

    public Task InstallAsync() => InstallAsync(PluginTypeId);

    public Task InstallAsync(string typeId, string? poolId = null) =>
        InstallAsync(typeId, poolId, PoolFixtureManifest.DllPath, PoolFixtureManifest.DllAssetName, PoolFixtureManifest.Json);

    public Task InstallBlocksOnlyAsync() =>
        InstallAsync(
            PoolFixtureManifest.BlocksOnlyTypeId, null, PoolFixtureManifest.BlocksOnlyDllPath, PoolFixtureManifest.BlocksOnlyDllAssetName,
            (_, version, sha256) => PoolFixtureManifest.BlocksOnlyJson(version, sha256));

    private async Task InstallAsync(
        string typeId, string? poolId, string dllPath, string dllAssetName, Func<string, string, string, string> manifestOf)
    {
        var dll = await File.ReadAllBytesAsync(dllPath);
        var sha256 = Convert.ToHexString(SHA256.HashData(dll)).ToLowerInvariant();
        var repositoryId = Guid.NewGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.PluginRepositories.Add(new PluginRepository(
                repositoryId, $"octocat/{typeId}", "Pool fixture repo", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, now));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repositoryId, ReleaseVersion, now,
                manifestOf(typeId, ReleaseVersion, sha256),
                $"https://github.com/octocat/{typeId}/releases/download/v{ReleaseVersion}/{dllAssetName}",
                sha256, isYanked: false, now));
            await db.SaveChangesAsync();
        }

        factory.GitHubHttpResponder = (request, _) => Task.FromResult(ArtifactOf(request, dll));
        installedTypes.Add(typeId);
        using var client = factory.CreateClient();
        var install = await Within(
            client.PostAsJsonAsync(
                $"/api/plugins/repositories/{repositoryId}/install",
                new InstallPluginFromRepositoryRequest(ReleaseVersion, "Pool fixture", IsEnabled: false, AcknowledgedAnomalies: [AcknowledgedAnomaly], PoolId: poolId)),
            PoolHostBounds.Rest,
            "the install answers");
        install.StatusCode.Should().Be(HttpStatusCode.Created, await install.Content.ReadAsStringAsync());
        await Task.WhenAll(new[] { B, C }.Select(replica => Waits.UntilAsync(
            () => OffersInstalledRelease(replica.Services, typeId),
            $"replica {replica.ReplicaId} offers the installed release of {typeId}",
            PoolHostBounds.Convergence)));
    }

    private static bool OffersInstalledRelease(IServiceProvider replica, string typeId)
    {
        var entry = replica.GetRequiredService<IConfigView<PluginTypeState>>().TryGet()?.Types.GetValueOrDefault(PluginTypeState.Fold(typeId));
        if (entry?.InstalledVersion != ReleaseVersion)
        {
            return false;
        }

        var registry = replica.GetRequiredService<PluginRegistry>();
        return registry.FindRegistered(typeId) is { } registered
            ? PluginTypeState.Offers(entry, registered)
            : registry.IsInstanceless(typeId, ReleaseVersion)
                && replica.GetRequiredService<IPooledPartsPlacement>().Types()
                    .Any(type => type.PluginTypeId == typeId && type.Version is null or ReleaseVersion);
    }

    public async Task<HostedPool> CreatePoolAsync()
    {
        var poolId = PoolDial.NewPoolId();
        pools.Add(poolId);
        await using var scope = B.Services.CreateAsyncScope();
        var (pool, token) = DeployedPoolRows.New(scope.ServiceProvider, poolId, "Pool host fact", requiredProcesses: 0);
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.Add(pool);
        await db.SaveChangesAsync();
        var hosted = new HostedPool(poolId, token);
        silos[poolId] = await StartSiloAsync(hosted);
        await Task.WhenAll(new[] { B, C }.Select(replica => Waits.UntilAsync(
            () => replica.Services.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>().Connected().Any(connected => connected.PoolId == poolId),
            $"replica {replica.ReplicaId} connects its client to the silo of {poolId}",
            PoolHostBounds.Admission)));
        return hosted;
    }

    public async Task LoseSiloAsync(HostedPool pool)
    {
        await silos[pool.Id].DisposeAsync();
        silos[pool.Id] = await StartSiloAsync(pool);
    }

    public async Task WaitConnectedEverywhereAsync(HostedPool pool)
    {
        await Task.WhenAll(new[] { B.Services, C.Services }.Select(host => Waits.UntilAsync(
            () => host.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>().Connected().Any(connected => connected.PoolId == pool.Id),
            "a replica connects its client to the silo of the pool",
            PoolHostBounds.Admission)));
        foreach (var host in new[] { B.Services, C.Services })
        {
            await host.GetRequiredService<PoolObserverRegistrar>().RoundAsync(CancellationToken.None);
        }
    }

    private async Task<IAsyncDisposable> StartSiloAsync(HostedPool pool)
    {
        var exits = new List<int>();
        var backend = new Reeve.PluginHost.Cluster.PoolBackendClient(B.Client, B.Client.BaseAddress!, pool.Token, exits.Add);
        var identity = await Reeve.PluginHost.Cluster.PoolCertificateFetch.FetchAsync(backend, CancellationToken.None);
        using var first = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        using var second = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        var siloPort = ((IPEndPoint)first.LocalEndpoint).Port;
        var gatewayPort = ((IPEndPoint)second.LocalEndpoint).Port;
        first.Stop();
        second.Stop();
        var endpoints = new Reeve.PluginHost.Cluster.PoolSiloEndpointSettings(siloPort, gatewayPort, IPAddress.Loopback, null, null);
        var files = Reeve.PluginHost.Files.PoolFileDirectory.Resolve(pool.Id, Path.Combine(Path.GetTempPath(), "reeve-pooled-" + Guid.NewGuid().ToString("N")));
        files.Prepare();
        var plan = new Reeve.PluginHost.Cluster.PoolSiloPlan(
            identity, backend, endpoints, new Reeve.PluginHost.Cluster.PoolAdvertisementChoice.Advertised(IPAddress.Loopback, siloPort, gatewayPort), Reeve.PluginHost.Protocol.PoolBuild.Current, files);
        return await Reeve.PluginHost.Cluster.PoolSilo.StartAsync(plan, new SilentLogs(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class SilentLogs : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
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

    public const string HostKeyProbe = "test.pool-host-key";

    public static IDisposable AnswerHostKeyProbe(FencedReplica replica) =>
        replica.Services.GetRequiredService<IReplicaRequestRelay>().Handle(HostKeyProbe, (_, _) => Task.FromResult(replica.ReplicaId));

    public static Task<OwnerAnswer> AskHostKeyAsync(FencedReplica from, string poolId) =>
        from.Services.GetRequiredService<IOwnerRouter>().AskOwnerAsync(
            PoolHostKey.Of(poolId),
            HostKeyProbe,
            "hello",
            new OwnerBudget(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), PoolHostKey.OwnerWait),
            CancellationToken.None);

    public static async Task WaitHostKeyAsync(FencedReplica from, FencedReplica host, HostedPool pool)
    {
        using var answering = AnswerHostKeyProbe(host);
        await Waits.UntilAsync(
            async () => await AskHostKeyAsync(from, pool.Id) == new OwnerAnswer.Ran(host.ReplicaId),
            $"replica {from.ReplicaId} reaches the pool {pool.Id} at replica {host.ReplicaId} by the pool's host key",
            PoolHostBounds.Admission);
    }

    public async Task AssignAsync(FencedReplica at, HostedPool pool, string typeId = PluginTypeId)
    {
        using var response = await TryAssignAsync(at, pool, typeId);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
    }

    public Task<HttpResponseMessage> TryAssignAsync(FencedReplica at, HostedPool pool, string typeId = PluginTypeId) =>
        Within(
            at.Client.PutAsync($"/api/plugins/pools/{pool.Id}/types/{typeId}", null),
            PoolHostBounds.Assign,
            "the type is assigned to the pool");

    public async Task WaitPlacedEverywhereAsync(HostedPool pool, string typeId)
    {
        await Task.WhenAll(new[] { factory.Services, B.Services, C.Services }.Select(host => Waits.UntilAsync(
            () => host.GetRequiredService<IPoolAssignments>().PoolOf(typeId) == pool.Id,
            $"a replica reads the type {typeId} as placed in {pool.Id}",
            PoolHostBounds.Convergence)));
    }

    public async Task WaitAssignedEverywhereAsync(HostedPool pool, string typeId = PluginTypeId)
    {
        await Task.WhenAll(new[] { factory.Services, B.Services, C.Services }.Select(host => Waits.UntilAsync(
            () => host.GetRequiredService<PluginRegistry>().Find(typeId) is PooledPluginFactory pooled && pooled.AssignedPool == pool.Id,
            $"a replica reads the type {typeId} as assigned to {pool.Id}",
            PoolHostBounds.Convergence)));
    }

    public async Task<Guid> CreateInstanceAsync(bool enabled, string typeId = PluginTypeId, IReadOnlyDictionary<string, string>? settings = null)
    {
        var config = new Dictionary<string, string>(settings ?? new Dictionary<string, string>()) { ["probe"] = probe.Path };
        var response = await Within(
            B.Client.PostAsJsonAsync(
                "/api/plugins/instances",
                new CreatePluginInstanceRequest(typeId, "Pool fixture instance", enabled, config)),
            PoolHostBounds.Rest,
            "the instance is created");
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var created = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instances.Add(created!.Id);
        return created.Id;
    }

    public async Task<Guid> SeedWorkloadAsync(FencedReplica at, Guid pluginInstanceId, string pluginTypeId, string workloadId)
    {
        var workloadInstanceId = Guid.NewGuid();
        await using var scope = at.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>().AddAsync(
            Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(workloadInstanceId, pluginInstanceId, pluginTypeId, workloadId, DateTimeOffset.UtcNow));
        await scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.KnownWorkloadInstanceIds>().ReadAsync(CancellationToken.None);
        return workloadInstanceId;
    }

    public static Task<PoolHostGatewaySession> ConnectGatewayAsync(FencedReplica at, Guid workloadInstanceId) =>
        PoolHostGatewaySession.ConnectAsync(at, workloadInstanceId, PoolHostBounds.Rest);

    public static Task WaitUnfencedAsync(FencedReplica at, Guid workloadInstanceId) =>
        Waits.UntilAsync(
            () => !at.Services.GetRequiredService<IWorkloadRegistrationFence>().IsFenced(workloadInstanceId, out _),
            "the replica lets a session of the workload instance register again",
            at.Services.GetRequiredService<IOptions<WorkloadGatewayOptions>>().Value.InstallFenceMaxHold);

    public void Track(Guid instanceId) => instances.Add(instanceId);

    public Task<HttpResponseMessage> StartConfigFlowAsync(FencedReplica at, string typeId) =>
        Within(
            at.Client.PostAsJsonAsync("/api/plugins/config-flow/start", new ConfigFlowStartRequest(typeId)),
            PoolHostBounds.PoolStart,
            "the configuration flow start is answered");

    public Task<HttpResponseMessage> StartActionFlowAsync(FencedReplica at, Guid instanceId, string actionId) =>
        Within(
            at.Client.PostAsync($"/api/plugins/{instanceId}/actions/{actionId}/start", null),
            PoolHostBounds.PoolStart,
            "the action flow start is answered");

    public Task<HttpResponseMessage> SubmitFlowAsync(FencedReplica at, string flowId, string stepId, IReadOnlyDictionary<string, object?> answers) =>
        Within(
            at.Client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit", new ConfigFlowSubmitRequest(stepId, answers)),
            PoolHostBounds.PoolStart,
            "the flow step is answered");

    public Task<HttpResponseMessage> StartRepairFlowAsync(FencedReplica at, Guid alertId) =>
        Within(
            at.Client.PostAsync($"/api/alerts/{alertId}/repair/start", null),
            PoolHostBounds.PoolStart,
            "the repair flow start is answered");

    public Task<HttpResponseMessage> SubmitRepairFlowAsync(FencedReplica at, Guid alertId, string flowId, string stepId) =>
        Within(
            at.Client.PostAsJsonAsync($"/api/alerts/{alertId}/repair/{flowId}/submit", new RepairFlowSubmitRequest(stepId, new Dictionary<string, object?>())),
            PoolHostBounds.PoolStart,
            "the repair flow step is answered");

    public async Task<Guid> RaiseRepairableAlertAsync(Guid instanceId, string repairFlowId)
    {
        await using var scope = B.Services.CreateAsyncScope();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var fingerprint = Reeve.Domain.Alerts.PluginIssueAlerts.FingerprintOf(instanceId, "pool-fixture-issue");
        await scope.ServiceProvider.GetRequiredService<Reeve.Application.Alerts.IAlertRegistry>().RaiseAsync(
            new Reeve.Application.Alerts.AlertRaiseRequest(
                fingerprint,
                Reeve.Domain.Entities.IssueSeverity.Warning,
                new Reeve.Domain.Alerts.AlertPayload("The pooled instance needs a repair.", null, repairFlowId, null, null),
                now));
        await factory.AwaitAppliedAsync(C.Services);
        return (await scope.ServiceProvider.GetRequiredService<Reeve.Application.Alerts.IAlertLookup>().FindAsync(fingerprint.Hash))!.Id;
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

    public async Task<Guid> SeedCameraAsync(Guid instanceId, string sourceId)
    {
        var deviceId = await factory.CreateLogicalDeviceAsync("Camera", "Pool fixture camera", null, instanceId, sourceId);
        await factory.AwaitAppliedAsync(B.Services);
        await factory.AwaitAppliedAsync(C.Services);
        return deviceId;
    }

    public static Task WaitRunningAsync(IServiceProvider host, Guid instanceId, Func<Task>? alsoEachPoll = null) =>
        Waits.UntilAsync(
            async () =>
            {
                if (alsoEachPoll is not null)
                {
                    await alsoEachPoll();
                }

                var manager = ManagerOf(host);
                return manager.IsInstanceRunning(instanceId) && manager.GetInputPlugin(instanceId) is not null;
            },
            "the instance manager of the replica registers the instance as running",
            PoolHostBounds.Registered);

    public static Task WaitRemoteAsync(IServiceProvider host, Guid instanceId) =>
        Waits.UntilAsync(
            () => ManagerOf(host).GetPlugin(instanceId) is not null,
            "the instance manager of the replica hands out the proxy of the instance that runs in its pool",
            PoolHostBounds.StatusView(host));

    public Task<HttpResponseMessage> PostEndpointAsync(FencedReplica at, string typeId, string body) =>
        Within(
            at.Client.PostAsync($"/api/plugins/{typeId}/probe", new StringContent(body, System.Text.Encoding.UTF8, "text/plain")),
            PoolHostBounds.Rest,
            "the plugin endpoint is answered");

    public Task<HttpResponseMessage> GetViewAsync(FencedReplica at, Guid instanceId) =>
        Within(
            at.Client.GetAsync($"/api/plugins/instances/{instanceId}/views/status"),
            PoolHostBounds.Rest,
            "the plugin view is answered");

    public Task<HttpResponseMessage> TestNotificationAsync(FencedReplica at, Guid instanceId) =>
        Within(
            at.Client.PostAsJsonAsync($"/api/integrations/{instanceId}/test-notification", new TestNotificationRequest("Pool fixture", "Pool fixture test")),
            PoolHostBounds.Rest,
            "the test notification is answered");

    public Task<HttpResponseMessage> ReloadAsync(FencedReplica at, Guid instanceId) =>
        Within(
            at.Client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null),
            PoolHostBounds.PoolStart,
            "the reload of the instance is answered");

    public async Task<int> AuditedAssignmentsAsync(string typeId, string poolId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var entries = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType == PluginPoolService.AssignedAuditEvent)
            .ToListAsync();
        return entries.Count(entry =>
        {
            using var metadata = JsonDocument.Parse(entry.MetadataJson!);
            return metadata.RootElement.GetProperty("pluginTypeId").GetString() == typeId
                && metadata.RootElement.GetProperty("toPoolId").GetString() == poolId;
        });
    }

    public async Task<string[]> AuditedReloadsAsync(Guid instanceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var entries = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType.StartsWith("plugin.reload."))
            .ToListAsync();
        return [.. entries.Where(entry => entry.MetadataJson?.Contains(instanceId.ToString(), StringComparison.OrdinalIgnoreCase) == true).Select(entry => entry.EventType).Order()];
    }

    public static async Task<string?> RawStateOfAsync(IServiceProvider host, Guid deviceId)
    {
        await using var scope = host.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.AsNoTracking().Include(item => item.Sources).SingleAsync(item => item.Id == deviceId);
        var state = await db.DeviceCurrentStates.AsNoTracking().SingleOrDefaultAsync(item => item.DeviceSourceId == device.Sources.Single().Id);
        return state?.RawPayloadJson?.RootElement.GetRawText();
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

    public async Task RestartCAsync()
    {
        var replicaId = C.ReplicaId;
        await BridgeC.DisposeAsync();
        await StopAsync(C);
        C = await factory.StartReplicaAsync($"{name}-c-again", Quickly(servicesAtC), settings, replicaId: replicaId);
        BridgeC = await PoolReplicaBridge.StartAsync(C.Server);
    }

    public static InstanceState.Running? RunningOf(IServiceProvider host, Guid instanceId) =>
        host.GetRequiredService<PooledProxies>().StateOf(instanceId) as InstanceState.Running;

    public async Task HomeOnAsync(FencedReplica home, Guid instanceId)
    {
        for (var attempt = 1; RunningOf(home.Services, instanceId)?.HomeReplicaId != home.ReplicaId; attempt++)
        {
            attempt.Should().BeLessThanOrEqualTo(3, "a reload right after {0} registers again pulls the spec from {0}", home.ReplicaId);
            var before = RunningOf(home.Services, instanceId)?.Incarnation;
            await home.Services.GetRequiredService<PoolObserverRegistrar>().RoundAsync(CancellationToken.None);
            using var reload = await ReloadAsync(home, instanceId);
            reload.StatusCode.Should().Be(HttpStatusCode.OK, await reload.Content.ReadAsStringAsync());
            await Waits.UntilAsync(
                () => RunningOf(home.Services, instanceId) is { } running && running.Incarnation != before,
                $"replica {home.ReplicaId} observes the reloaded instance running",
                PoolHostBounds.Settled);
        }
    }

    public async Task StopAsync(FencedReplica replica)
    {
        if (stopped.Add(replica))
        {
            await factory.StopReplicaAsync(replica);
        }
    }

    public static Task WaitRegistryKnowsLiveReplicasAsync(FencedReplica at) =>
        Waits.UntilAsync(
            async () =>
            {
                var pool = at.Services.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>().Connected().First();
                return await pool.Client.GetGrain<IHostRegistryGrain>(pool.PoolId).Replicas() is not null;
            },
            "the registry of the pool lists the live replicas after its warm-up",
            Reeve.PluginHost.Grains.Envelope.HostRegistryTimings.RegisterInterval + PoolHostBounds.Settled);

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
        var failures = new List<Exception>();
        using var client = factory.CreateClient();
        foreach (var instanceId in instances)
        {
            await AttemptAsync(failures, async () =>
            {
                using var delete = await Within(B.Client.DeleteAsync($"/api/plugins/instances/{instanceId}"), PoolHostBounds.Rest, "the instance is deleted");
                delete.IsSuccessStatusCode.Should().BeTrue("the instance is deleted so the type can be uninstalled: {0}", await delete.Content.ReadAsStringAsync());
            });
        }

        foreach (var process in processes)
        {
            await AttemptAsync(failures, async () => await process.DisposeAsync());
        }

        foreach (var silo in silos.Values)
        {
            await AttemptAsync(failures, async () => await silo.DisposeAsync());
        }

        foreach (var typeId in installedTypes)
        {
            await AttemptAsync(failures, async () =>
            {
                var uninstall = await Within(client.DeleteAsync($"/api/plugins/types/{typeId}"), PoolHostBounds.Rest, "the type is uninstalled");
                uninstall.StatusCode.Should().Be(HttpStatusCode.NoContent, await uninstall.Content.ReadAsStringAsync());
            });
        }

        foreach (var poolId in pools)
        {
            await AttemptAsync(failures, async () =>
            {
                var delete = await Within(client.DeleteAsync($"/api/plugins/pools/{poolId}"), PoolHostBounds.Rest, "the pool is deleted");
                delete.StatusCode.Should().Be(HttpStatusCode.NoContent, await delete.Content.ReadAsStringAsync());
            });
        }

        await AttemptAsync(failures, async () => await BridgeB.DisposeAsync());
        await AttemptAsync(failures, async () => await BridgeC.DisposeAsync());
        await AttemptAsync(failures, () => StopAsync(C));
        await AttemptAsync(failures, () => StopAsync(B));
        await AttemptAsync(failures, () =>
        {
            probe.Dispose();
            return Task.CompletedTask;
        });
        await AttemptAsync(failures, () => factory.RestoreFleetAsync(historyFailure));
        if (failures.Count == 0)
        {
            return;
        }

        if (historyFailure is null && failures.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        throw new AggregateException(historyFailure is null ? failures : [historyFailure, .. failures]);
    }

    private static async Task AttemptAsync(List<Exception> failures, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception exception)
        {
            failures.Add(exception);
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
