using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;

using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Plugins;

public interface IDemoContentSeeder
{
    Task<DemoSeedResult> SeedAsync(DemoContentTarget target, CancellationToken cancellationToken);
}

public sealed partial class VirtualDevicesDemoContentSeeder(
    ReeveDbContext dbContext,
    Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext workloadsDbContext,
    IHttpClientFactory httpClientFactory,
    IPluginInstanceManager pluginInstanceManager,
    IResourceIndexService resourceIndexService,
    IPluginRepositoryService pluginRepositoryService,
    IPluginManagementService pluginManagementService,
    DemoContentBuilder contentBuilder,
    Reeve.Cluster.IReplicaPhase replicaPhase,
    IDemoWorkloadPreflight workloadPreflight,
    Runtime.IPluginRuntimeState runtimeState,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    ILogger<VirtualDevicesDemoContentSeeder> logger) : IDemoContentSeeder
{
    private const string VirtualDevicesPluginTypeId = VirtualDevicesRelease.PluginTypeId;

    internal static readonly TimeSpan DefaultSimulatorCallTimeout = TimeSpan.FromSeconds(15);

    internal TimeSpan SimulatorCallTimeout { get; init; } = DefaultSimulatorCallTimeout;

    private const int SimulatorPort = 5179;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SyncPollInterval = TimeSpan.FromMilliseconds(500);

    internal static readonly TimeSpan DefaultWorkloadHealthTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan WorkloadHealthPollInterval = TimeSpan.FromSeconds(2);

    internal TimeSpan WorkloadHealthTimeout { get; init; } = DefaultWorkloadHealthTimeout;

    public async Task<DemoSeedResult> SeedAsync(DemoContentTarget target, CancellationToken cancellationToken)
    {
        var (resolvedInstance, instanceFailure) = await ResolveInstanceAsync(cancellationToken);
        if (instanceFailure is not null)
        {
            return instanceFailure;
        }

        var instance = resolvedInstance!;
        LogWaitingForSimulatorWorkload(logger, WorkloadHealthTimeout.TotalSeconds, instance.Id);
        if (await WaitForWorkloadHealthyAsync(instance.Id, cancellationToken) is { } unhealthy)
        {
            logger.LogWarning("The virtual-devices simulator workload is not healthy: {Reason}", unhealthy);
            return DemoSeedResult.WorkloadNotHealthy(unhealthy);
        }

        if (await SeedSimulatorAsync(instance.Id, cancellationToken) is { } simulatorFailure)
        {
            return DemoSeedResult.SimulatorUnavailable(simulatorFailure);
        }

        var (plugin, pluginFailure) = await AcquirePluginAsync(instance, cancellationToken);
        if (pluginFailure is not null)
        {
            return pluginFailure;
        }

        if (plugin is not null)
        {
            try
            {
                await plugin.TriggerResyncAsync(cancellationToken);
            }
            catch (Exception ex) when (IsNotCallerCancellation(ex, cancellationToken))
            {
                logger.LogInformation(ex, "Virtual-devices resync nudge failed during demo seed; relying on session-plane discovery.");
            }
        }

        var deviceIds = await WaitForSyncedDevicesAsync(instance.Id, cancellationToken);
        if (deviceIds.Count == 0)
        {
            logger.LogWarning("No virtual devices synced into the database within {Timeout}s; skipping demo content.", SyncTimeout.TotalSeconds);
            return DemoSeedResult.NoDevicesSynced();
        }

        var rooms = await FetchSimulatorRoomsAsync(instance.Id, cancellationToken);
        await contentBuilder.BuildAsync(target, deviceIds, rooms, cancellationToken);

        return DemoSeedResult.Seeded(deviceIds.Count);
    }

    private async Task<(Domain.Entities.PluginInstance? Instance, DemoSeedResult? Failure)> ResolveInstanceAsync(CancellationToken cancellationToken)
    {
        var instance = await FindVirtualDevicesInstanceAsync(cancellationToken);
        if (instance is null)
        {
            var install = await EnsureVirtualDevicesInstalledAsync(cancellationToken);
            if (install.PreflightBlocker is { } blocker)
            {
                return (null, DemoSeedResult.PreflightFailed(blocker));
            }

            if (!install.Success)
            {
                logger.LogWarning("Could not install the virtual-devices plugin from the official index: {Reason}", install.Reason);
                return (null, DemoSeedResult.PluginInstallFailed(install.Reason!));
            }

            instance = await FindVirtualDevicesInstanceAsync(cancellationToken);
            if (instance is null)
            {
                logger.LogWarning("virtual-devices plugin reported installed but no instance is present.");
                return (null, DemoSeedResult.PluginInstallFailed("The plugin instance was not found after a reportedly successful install."));
            }
        }

        return (instance, null);
    }

    private async Task<(Reeve.PluginAbstractions.IInputPlugin? Plugin, DemoSeedResult? Failure)> AcquirePluginAsync(
        Domain.Entities.PluginInstance instance, CancellationToken cancellationToken)
    {
        var plugin = pluginInstanceManager.GetInputPlugin(instance.Id);
        if (plugin is null)
        {
            if (replicaPhase.Current != Reeve.Cluster.ReplicaPhase.Serving)
            {
                LogVirtualDevicesReplicaNotServing(logger, instance.Id);
                return (null, DemoSeedResult.PluginNotRunning());
            }

            if (await EnsureStartedAsync(instance.Id, cancellationToken) is { } notStarted)
            {
                logger.LogWarning("Virtual-devices plugin instance {InstanceId} is not running; cannot seed demo devices: {Reason}", instance.Id, notStarted);
                return (null, DemoSeedResult.PluginNotRunning(notStarted));
            }

            plugin = pluginInstanceManager.GetInputPlugin(instance.Id);
        }

        return (plugin, null);
    }

    private static bool IsNotCallerCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private async Task<string?> EnsureStartedAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        LogStartingVirtualDevicesForSeeding(logger, instanceId);
        var result = await pluginInstanceManager.StartInstanceWithResultAsync(instanceId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result switch
        {
            Runtime.CallResult.Ok => null,
            Runtime.CallResult.NotStarted { Reason: Runtime.NotStartedReason.RowDisabled } =>
                "The virtual-devices plugin instance is disabled. Enable it under Integrations, then seed the demo content again.",
            Runtime.CallResult.NotStarted { Reason: Runtime.NotStartedReason.RowGone } =>
                "The virtual-devices plugin instance was deleted while the run started it. Seed the demo content again.",
            Runtime.CallResult.Failed failed => $"The virtual-devices plugin instance failed to start: {failed.Reason}",
            Runtime.CallResult.SkippedSafeMode =>
                "This replica runs in safe mode, which starts no plugin, so the virtual-devices plugin instance is not running.",
            _ => $"The virtual-devices plugin instance did not start on this replica ({result}).",
        };
    }

    private Task<Domain.Entities.PluginInstance?> FindVirtualDevicesInstanceAsync(CancellationToken cancellationToken) =>
        VirtualDevicesRelease.FindInstanceAsync(dbContext, cancellationToken);

    private async Task<(bool Success, string? Reason, string? PreflightBlocker)> EnsureVirtualDevicesInstalledAsync(CancellationToken cancellationToken)
    {
        var actorUserId = await VirtualDevicesRelease.FindInstallingAdministratorAsync(dbContext, cancellationToken);
        if (actorUserId == Guid.Empty)
        {
            return (false, "No built-in administrator exists to authorize the plugin install.", null);
        }

        if (await VirtualDevicesRelease.FindInstallationAsync(dbContext, cancellationToken) is { } installed)
        {
            if (await workloadPreflight.FindBlockerAsync(installed.RepositoryId, installed.InstalledVersion, cancellationToken) is { } installedBlocker)
            {
                return (false, null, installedBlocker);
            }

            return await CreateInstanceAsync(
                actorUserId, installed.InstalledVersion, ex => DescribeInstalledTypeCreateFailure(ex, installed.InstalledVersion), cancellationToken);
        }

        var officialIndexId = await VirtualDevicesRelease.FindOfficialIndexAsync(dbContext, cancellationToken);
        if (officialIndexId == Guid.Empty)
        {
            return (false, "The official plugin index is not configured, so virtual-devices cannot be installed.", null);
        }

        try
        {
            await resourceIndexService.SyncIndexAsync(actorUserId, officialIndexId, cancellationToken);
        }
        catch (Exception ex) when (IsNotCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Syncing the official plugin index failed.");
            return (false, $"Syncing the official plugin index failed: {ex.Message}", null);
        }

        var (repositoryId, version, hostRefusal) = await VirtualDevicesRelease.FindLatestAsync(
            dbContext, officialIndexId, release => VirtualDevicesRelease.HostRefusal(release, hostRuntime), cancellationToken);
        if (hostRefusal is not null)
        {
            return (false, $"No virtual-devices release in the official index runs on this backend: {hostRefusal}", null);
        }

        if (repositoryId is null || version is null)
        {
            return (false, "The official index does not advertise the virtual-devices plugin (check the index sync).", null);
        }

        if (await workloadPreflight.FindBlockerAsync(repositoryId.Value, version, cancellationToken) is { } blocker)
        {
            return (false, null, blocker);
        }

        InstallPluginFromRepositoryResponse response;
        try
        {
            response = await pluginRepositoryService.InstallAsync(
                actorUserId,
                repositoryId.Value,
                new InstallPluginFromRepositoryRequest(
                    Version: version,
                    DisplayName: "Virtual Devices",
                    IsEnabled: true,
                    AcknowledgedAnomalies: [PluginAnomalyCodes.UnsignedInstall],
                    WorkloadConsentAcknowledged: true),
                caller: CapabilityCaller.System,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (IsNotCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Installing the virtual-devices plugin {Version} from the official index failed.", version);
            return (false, $"Installing the virtual-devices plugin {version} failed: {ex.Message}", null);
        }

        if (response.HostUpgradeReason is { } hostUpgradeReason)
        {
            return (false, $"The virtual-devices plugin cannot run on this backend: {hostUpgradeReason}", null);
        }

        if (response.ArtifactRejectedReason is { } rejected)
        {
            return (false, $"The virtual-devices plugin artifact was refused on this backend: {rejected}", null);
        }

        if (response.RequiresRestart)
        {
            return (false, "The virtual-devices plugin installed but is not active on this replica; restart the backend to load it.", null);
        }

        return await CreateInstanceAsync(actorUserId, version, describeFailure: null, cancellationToken);
    }

    private string? DescribeInstalledTypeCreateFailure(Exception exception, string version)
    {
        if (exception is not (PluginTypeNotFoundException or PluginTypeNotLoadedException))
        {
            return null;
        }

        var refusal = runtimeState.Read(VirtualDevicesPluginTypeId).Occurrences
            .Where(o => o.Key.Subject is Runtime.FaultSubject.Registration && (o.Key.Version is null || o.Key.Version == version))
            .MaxBy(o => o.LatestSequence);
        if (refusal is not null)
        {
            return $"The virtual-devices plugin {version} is installed, but this replica refused to load it: {refusal.LatestReason}";
        }

        return exception is PluginTypeNotLoadedException or PluginTypeNotRunnableHereException
            ? $"The virtual-devices plugin {version} is installed but not active on this replica; restart the backend to load it."
            : null;
    }

    private async Task<(bool Success, string? Reason, string? PreflightBlocker)> CreateInstanceAsync(
        Guid actorUserId, string version, Func<Exception, string?>? describeFailure, CancellationToken cancellationToken)
    {
        PluginInstanceResponse created;
        try
        {
            created = await pluginManagementService.CreateInstanceAsync(
                actorUserId,
                new CreatePluginInstanceRequest(
                    VirtualDevicesPluginTypeId,
                    "Virtual Devices",
                    IsEnabled: true,
                    new Dictionary<string, string>(StringComparer.Ordinal)),
                cancellationToken,
                caller: CapabilityCaller.System);
        }
        catch (Exception ex) when (IsNotCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Creating the virtual-devices plugin instance after install {Version} failed.", version);
            return (false, describeFailure?.Invoke(ex) ?? $"Creating the virtual-devices plugin instance failed: {ex.Message}", null);
        }

        LogVirtualDevicesInstalled(logger, version, created.Id);

        return (true, null, null);
    }

    private async Task<string?> WaitForWorkloadHealthyAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + WorkloadHealthTimeout;
        while (true)
        {
            var workloads = await workloadsDbContext.WorkloadInstances
                .AsNoTracking()
                .Where(instance => instance.GroupInstanceId == pluginInstanceId)
                .ToListAsync(cancellationToken);
            if (workloads.Count > 0 && workloads.All(w => w.State == WorkloadInstanceState.Healthy))
            {
                return null;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return DescribeUnhealthy(workloads, WorkloadHealthTimeout);
            }

            await Task.Delay(WorkloadHealthPollInterval, cancellationToken);
        }
    }

    internal static string DescribeUnhealthy(IReadOnlyCollection<WorkloadInstance> workloads, TimeSpan timeout)
    {
        var prefix = $"The virtual-devices simulator workload did not become healthy within {timeout.TotalSeconds:0} s";
        return VirtualDevicesRelease.DescribeUnhealthyWorkloads(workloads) is { } states
            ? $"{prefix}: {states}. See the plugin's workloads for details."
            : $"{prefix}: the plugin instance has no workload yet.";
    }

    private async Task<string?> SeedSimulatorAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var baseUrl = await ResolveBaseUrlAsync(instanceId, cancellationToken);
        if (baseUrl is null)
        {
            logger.LogWarning(
                "Could not resolve a virtual-devices simulator base URL for instance {InstanceId} (no VIRTUAL_DEVICES_BASE_URL env and no simulator workload); cannot seed the demo catalog.",
                instanceId);
            return "The virtual-devices simulator has no address: the plugin instance has no simulator workload.";
        }

        var endpoint = Endpoint(baseUrl, "api/seed");
        try
        {
            using var response = await CreateClient().PostAsync(endpoint, content: null, cancellationToken);
            response.EnsureSuccessStatusCode();
            logger.LogInformation("Seeded virtual-devices simulator demo catalog.");
            return null;
        }
        catch (Exception ex) when (IsNotCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Could not reach the virtual-devices simulator at {Endpoint} to seed the demo catalog.", endpoint);
            return DescribeSimulatorFailure(ex, endpoint, SimulatorCallTimeout);
        }
    }

    internal static string DescribeSimulatorFailure(Exception exception, Uri endpoint, TimeSpan timeout) => exception switch
    {
        OperationCanceledException => $"The virtual-devices simulator at {endpoint} did not answer within {timeout.TotalSeconds:0} s. "
            + "Check that the backend can reach plugin workloads (a network policy may be dropping the traffic).",
        HttpRequestException { StatusCode: { } status } => $"The virtual-devices simulator at {endpoint} answered {(int)status} {status}.",
        HttpRequestException { InnerException: SocketException socket } => $"The virtual-devices simulator at {endpoint} could not be reached: {socket.Message}",
        _ => $"The virtual-devices simulator at {endpoint} could not be reached: {exception.Message}",
    };

    private async Task<IReadOnlyDictionary<string, Guid>> WaitForSyncedDevicesAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + SyncTimeout;
        var previousCount = -1;
        while (true)
        {
            var devices = await dbContext.LogicalDevices
                .AsNoTracking()
                .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId))
                .Select(d => new { d.Id, ExternalId = d.Sources.First(s => s.PluginInstanceId == instanceId).ExternalId })
                .ToListAsync(cancellationToken);

            if (HasDeviceCountSettled(devices.Count, previousCount, DateTimeOffset.UtcNow >= deadline))
            {
                return devices.ToDictionary(d => d.ExternalId, d => d.Id, StringComparer.Ordinal);
            }

            previousCount = devices.Count;
            await Task.Delay(SyncPollInterval, cancellationToken);
        }
    }

    internal static bool HasDeviceCountSettled(int currentCount, int previousCount, bool deadlineReached) =>
        (currentCount > 0 && currentCount == previousCount) || deadlineReached;

    private async Task<IReadOnlyDictionary<string, string>> FetchSimulatorRoomsAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            var baseUrl = await ResolveBaseUrlAsync(instanceId, cancellationToken);
            if (baseUrl is null)
            {
                logger.LogWarning("Could not resolve a virtual-devices simulator base URL for instance {InstanceId} to fetch room metadata; devices stay unassigned.", instanceId);
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var devices = await CreateClient().GetFromJsonAsync<IReadOnlyCollection<SimulatorDevice>>(Endpoint(baseUrl, "api/devices"), JsonOptions, cancellationToken)
                ?? [];
            return devices
                .Where(d => !string.IsNullOrWhiteSpace(d.SourceId) && !string.IsNullOrWhiteSpace(d.Room))
                .GroupBy(d => d.SourceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Room!, StringComparer.Ordinal);
        }
        catch (Exception ex) when (IsNotCallerCancellation(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Could not fetch room metadata from the virtual-devices simulator.");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private HttpClient CreateClient()
    {
        var client = httpClientFactory.CreateClient("virtual-devices");
        client.Timeout = SimulatorCallTimeout;
        var apiKey = Environment.GetEnvironmentVariable("VIRTUAL_DEVICES_API_KEY");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }

        return client;
    }

    private static Uri Endpoint(string baseUrl, string relativePath) => new(new Uri(baseUrl + "/", UriKind.Absolute), relativePath);

    private async Task<string?> ResolveBaseUrlAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var fromEnv = Environment.GetEnvironmentVariable("VIRTUAL_DEVICES_BASE_URL");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv.Trim().TrimEnd('/');
        }

        var workloads = await workloadsDbContext.WorkloadInstances
            .AsNoTracking()
            .Where(instance => instance.GroupInstanceId == instanceId)
            .ToListAsync(cancellationToken);
        var simulator = workloads.Count > 0 ? workloads[0] : null;
        if (simulator is null)
        {
            return null;
        }

        var host = DefaultWorkloadResourceNamer.Instance.ObjectName(
            new WorkloadNamingSubject { GroupId = simulator.GroupId, WorkloadId = simulator.WorkloadId, Inst8 = simulator.Inst8 });
        return $"http://{host}:{SimulatorPort}";
    }

    private sealed record SimulatorDevice(string SourceId, string? Room);

    [LoggerMessage(Level = LogLevel.Information, Message = "Waiting up to {TimeoutSeconds:0}s for the simulator workload of virtual-devices instance {InstanceId} to be healthy.")]
    private static partial void LogWaitingForSimulatorWorkload(ILogger logger, double timeoutSeconds, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Virtual-devices plugin instance {InstanceId} is not started for demo seeding: this replica does not serve yet.")]
    private static partial void LogVirtualDevicesReplicaNotServing(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Virtual-devices plugin instance {InstanceId} is not dispatchable here; starting it for demo seeding.")]
    private static partial void LogStartingVirtualDevicesForSeeding(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Installed the virtual-devices plugin {Version} and created instance {InstanceId}.")]
    private static partial void LogVirtualDevicesInstalled(ILogger logger, string version, Guid instanceId);
}
