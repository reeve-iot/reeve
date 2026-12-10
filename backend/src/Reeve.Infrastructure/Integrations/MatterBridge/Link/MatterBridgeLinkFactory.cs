using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using RunningLink = Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost.RunningLink;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeLinkFactory(
    MatterBridgeLinkFactory.Feeds feeds,
    MatterBridgeLinkFactory.Relays relays,
    MatterBridgeLinkFactory.Services services,
    MatterBridgeLinkFactory.Cluster cluster,
    Func<CancellationToken, Task> reconcileExposure,
    TimeProvider timeProvider,
    ILogger logger)
{
    private static readonly PluginManifestPermissions Requested = new(
        Codes:
        [
            PluginPermissions.DevicesRead,
            PluginPermissions.DevicesControl,
            PluginPermissions.ScenesControl,
            PluginPermissions.Settings,
        ],
        RequiredCodes: [],
        DeviceTypeNames: [],
        Hosts: []);

    internal sealed record Feeds(
        InfrastructureDeviceStateFeed DeviceState,
        InfrastructureTypedDeviceStateFeed TypedDeviceState,
        InfrastructureDeviceEventFeed DeviceEvents,
        IPluginDeviceOwnershipIndex OwnershipIndex);

    internal sealed record Relays(
        IMatterBridgeSessionChannel SessionChannel,
        IMatterBridgeLiveStateRelay LiveState,
        IMatterBridgeButtonPressRelay ButtonPress,
        IMatterBridgeLiveStateReader LiveStateReader);

    internal sealed record Services(
        IServiceScopeFactory ScopeFactory,
        ILoggerFactory LoggerFactory,
        IPluginHostServicesFactory HostServicesFactory,
        IPluginSystemUserResolver SystemUserResolver,
        ISystemClock SystemClock,
        DomainMetrics Metrics,
        ISystemAlertBus? SystemAlertBus);

    internal sealed record Cluster(
        IMatterBridgeLinkGate LinkGate,
        IClusterGenerations Generations,
        IClusterScopeAccessor Scopes,
        bool Clustered);

    internal async Task<RunningLink> BuildLinkAsync(MatterBridgeLinkConfig config, CancellationToken ct)
    {
        var options = config.Options;
        var instanceId = MatterBridgeWellKnownIds.MatterBridge;
        using var ingestViewScope = services.ScopeFactory.CreateScope();
        var ingestViewCache = ingestViewScope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>();

        var eventSink = new InfrastructureDeviceEventSink(
            instanceId,
            services.ScopeFactory,
            ingestViewCache,
            feeds.DeviceState,
            feeds.TypedDeviceState,
            feeds.DeviceEvents,
            services.SystemClock,
            services.LoggerFactory.CreateLogger<InfrastructureDeviceEventSink>(),
            MatterBridgeWellKnownIds.AdapterType,
            feeds.OwnershipIndex);

        var issueRegistry = new PluginIssueRegistry(
            instanceId,
            services.ScopeFactory,
            services.SystemClock,
            services.LoggerFactory.CreateLogger($"MatterBridge.{instanceId:N}.IssueRegistry"),
            services.SystemAlertBus);

        IPluginHostServices? hostServices = null;
        try
        {
            var systemUserId = await services.SystemUserResolver.GetSystemUserIdAsync(ct).ConfigureAwait(false);

            hostServices = await services.HostServicesFactory.CreateAsync(
                new PluginHostServicesContext(
                    PluginHostServicesFlow.SteadyState,
                    InstanceId: instanceId,
                    IdIsPluginInstance: false,
                    RepositoryId: PluginGrant.BundledRepositoryId,
                    PluginTypeId: MatterBridgeWellKnownIds.AdapterType,
                    Requested: Requested,
                    SystemUserId: systemUserId,
                    Logger: services.LoggerFactory.CreateLogger($"MatterBridge.{instanceId:N}"),
                    DeviceEvents: eventSink,
                    IssueRegistry: issueRegistry,
                    BuiltOn: config.Pin),
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var linkGate = cluster.LinkGate;
            var running = new RunningLink(
                options,
                hostServices,
                services.ScopeFactory,
                services.SystemClock,
                eventSink,
                feeds.DeviceEvents,
                feeds.TypedDeviceState,
                relays.LiveState,
                relays.ButtonPress,
                relays.LiveStateReader,
                cluster.Generations,
                cluster.Scopes,
                cluster.Clustered,
                linkGate.EnsureOwner,
                () => linkGate.IsOwner,
                services.Metrics,
                reconcileExposure,
                relays.SessionChannel,
                services.LoggerFactory.CreateLogger<RunningLink>())
            {
                TimeProvider = timeProvider,
                GrantState = config.Grant,
            };

            await running.StartAsync(ct).ConfigureAwait(false);
            return running;
        }
        catch
        {
            await DisposePartialAsync(hostServices, eventSink).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DisposePartialAsync(IPluginHostServices? hostServices, InfrastructureDeviceEventSink eventSink)
    {
        if (hostServices is IAsyncDisposable hostServicesDisposable)
        {
            try { await hostServicesDisposable.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupException)
            {
                logger.LogWarning(cleanupException, "Matter bridge failed to dispose partially built host services.");
            }
        }
        try { await eventSink.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanupException)
        {
            logger.LogWarning(cleanupException, "Matter bridge failed to dispose a partially built event sink.");
        }
    }
}
