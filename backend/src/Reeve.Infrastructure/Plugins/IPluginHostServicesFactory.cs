using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins;

public enum PluginHostServicesFlow
{
    SteadyState,
    Repair,
    ConfigFlow,
}

public interface IPluginHostServicesFactory
{
    Task<IPluginHostServices> CreateAsync(PluginHostServicesContext context, CancellationToken ct = default);
}

public sealed record PluginHostServicesContext(
    PluginHostServicesFlow Flow,
    Guid InstanceId,
    bool IdIsPluginInstance,
    Guid RepositoryId,
    string PluginTypeId,
    PluginManifestPermissions Requested,
    Guid SystemUserId,
    ILogger Logger,
    IDeviceEventSink? DeviceEvents = null,
    IPluginIssueRegistry? IssueRegistry = null,
    PluginConfig? BuiltOn = null,
    IReadOnlyDictionary<string, string>? Config = null,
    IReadOnlyCollection<PluginConfigField>? ConfigSchema = null)
{
    public Guid? PluginInstanceId => IdIsPluginInstance ? InstanceId : null;
}

public interface IPluginGrantStore
{
    Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken ct);
}

public interface ISubFacadeWiring
{
    IReadOnlyDictionary<Type, object> Wire(
        IReadOnlyCollection<string> effectiveCodes,
        PluginDeviceTypeScope effectiveDeviceTypes,
        PluginEgressScope egress,
        PluginHostServicesContext context);
}
