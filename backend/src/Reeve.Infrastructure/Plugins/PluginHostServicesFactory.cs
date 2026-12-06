using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginHostServicesFactory : IPluginHostServicesFactory
{
    private readonly IPluginGrantStore grantStore;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IDataProtectionProvider dataProtectionProvider;
    private readonly Func<IMemoryCache> cacheFactory;
    private readonly ISubFacadeWiring subFacadeWiring;
    private readonly ILoggerFactory loggerFactory;
    private readonly IReplicaIdentity replicaIdentity;
    private readonly IKnownSecretRegistry knownSecretRegistry;

    public PluginHostServicesFactory(
        IPluginGrantStore grantStore,
        IServiceScopeFactory scopeFactory,
        IDataProtectionProvider dataProtectionProvider,
        Func<IMemoryCache> cacheFactory,
        ISubFacadeWiring subFacadeWiring,
        ILoggerFactory loggerFactory,
        IReplicaIdentity replicaIdentity,
        IKnownSecretRegistry knownSecretRegistry)
    {
        this.grantStore = grantStore;
        this.scopeFactory = scopeFactory;
        this.dataProtectionProvider = dataProtectionProvider;
        this.cacheFactory = cacheFactory;
        this.subFacadeWiring = subFacadeWiring;
        this.loggerFactory = loggerFactory;
        this.replicaIdentity = replicaIdentity;
        this.knownSecretRegistry = knownSecretRegistry;
    }

    public async Task<IPluginHostServices> CreateAsync(PluginHostServicesContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var stored = context.Flow == PluginHostServicesFlow.ConfigFlow
            ? null
            : context.BuiltOn is { } builtOn
                ? builtOn.Get<Plugins.Cluster.PluginGrantState>(Plugins.Cluster.PluginGrantConvergence.AggregateType)
                    .Lookup(context.RepositoryId, context.PluginTypeId)
                : await grantStore.LoadAsync(context.RepositoryId, context.PluginTypeId, ct).ConfigureAwait(false);
        var effective = context.Flow == PluginHostServicesFlow.ConfigFlow
            ? PluginEffectiveGrant.AtRequested(context.Requested)
            : PluginEffectiveGrant.Resolve(context.RepositoryId, context.Requested, stored);

        var effectiveCodes = effective.Codes;
        var effectiveTypes = effective.DeviceTypes;
        var configHosts = context.Flow == PluginHostServicesFlow.SteadyState
            ? PluginConfigHosts.Resolve(effective.Hosts.Tokens, context.Config)
            : PluginConfigHostResolution.None;
        var egress = PluginEgressScope.FromGrant(effective.Hosts, configHosts.Hosts, context.Logger);
        if (context.Flow == PluginHostServicesFlow.SteadyState && context.Config is not null)
            await ReportConfigHostsAsync(context, configHosts).ConfigureAwait(false);

        var dataProtector = new PluginInstanceDataProtector(dataProtectionProvider, context.PluginTypeId, context.InstanceId,
            knownSecretRegistry);
        var auditSink = new PluginAuditSink(scopeFactory, context.PluginTypeId, context.InstanceId);
        var deviceEvents = context.DeviceEvents ?? ConfigFlowNoOpDeviceEventSink.Instance;
        var issueRegistry = context.IssueRegistry ?? ConfigFlowNoOpPluginIssueRegistry.Instance;
        var replicaId = replicaIdentity.ReplicaId;
        var logger = context.Logger;

        var bag = subFacadeWiring.Wire(effectiveCodes, effectiveTypes, egress, context);
        var cache = cacheFactory();
        var ownedResources = new List<object> { cache };
        if (bag is IPluginOwnedResources explicitlyOwned) ownedResources.AddRange(explicitlyOwned.OwnedResources);

        return new PluginHostServices(
            auditSink: auditSink,
            deviceEvents: deviceEvents,
            cache: cache,
            logger: logger,
            issueRegistry: issueRegistry,
            dataProtector: dataProtector,
            replicaId: replicaId,
            grantedPermissions: effectiveCodes,
            grantedDeviceTypes: effectiveTypes,
            bag: bag,
            ownedResources: ownedResources)
        {
            GrantSnapshot = context.Flow == PluginHostServicesFlow.ConfigFlow
                ? null
                : new PluginGrantSnapshot(context.PluginTypeId, context.RepositoryId, context.Requested, effective),
        };
    }

    private static async Task ReportConfigHostsAsync(PluginHostServicesContext context, PluginConfigHostResolution resolution)
    {
        if (resolution.Hosts.Count > 0)
        {
            if (context.Logger.IsEnabled(LogLevel.Information))
            {
                var configHosts = string.Join(", ", resolution.Hosts.Select(host => host.Display));
                LogPluginInstanceMayReachThrough(context.Logger, context.InstanceId, context.PluginTypeId, configHosts);
            }
        }

        var registry = context.IssueRegistry;
        if (registry is null) return;
        try
        {
            if (resolution.InvalidFields.Count == 0)
            {
                await registry.ClearIssueAsync(PluginConfigHosts.InvalidIssueCode, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var fields = resolution.InvalidFields.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var labels = PluginConfigHosts.LabelsOf(fields, context.ConfigSchema).Select(label => $"'{label}'");
            context.Logger.LogWarning(
                "Plugin instance {InstanceId} ({PluginTypeId}) starts without the hosts of config field(s) {Fields}: the stored value is not a valid address.",
                context.InstanceId, context.PluginTypeId, string.Join(", ", fields));
            await registry.RaiseIssueAsync(
                PluginConfigHosts.InvalidIssueCode,
                Reeve.PluginAbstractions.Repairs.IssueSeverity.Warning,
                $"Config field(s) {string.Join(", ", labels)} hold an address that is not valid, so the instance cannot reach it.",
                fixHint: "Open the instance settings and enter a valid address (a URL, or a host name or IP with an optional port) in the named fields.",
                metadata: new Dictionary<string, object?> { ["fields"] = fields },
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.LogWarning(ex, "Could not update the {Code} repair issue of plugin instance {InstanceId}.",
                PluginConfigHosts.InvalidIssueCode, context.InstanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} ({PluginTypeId}) may reach {ConfigHosts} through the addresses entered in its config.")]
    private static partial void LogPluginInstanceMayReachThrough(ILogger logger, Guid instanceId, string pluginTypeId, string configHosts);
}
