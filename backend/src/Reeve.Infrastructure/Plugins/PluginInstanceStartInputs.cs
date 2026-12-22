using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginInstanceStartInputs
{
    internal const string SecretUnreadableIssue = "secret_unreadable";

    internal static async Task<string?> RefuseUnreadableSecretsAsync(
        Guid instanceId, IReadOnlyCollection<string> unreadableFields, PluginIssueRegistry issueRegistry, CancellationToken cancellationToken)
    {
        if (unreadableFields.Count == 0)
            return null;

        var fields = string.Join(", ", unreadableFields.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        var reason = $"Plugin instance {instanceId} cannot start because secret field(s) {fields} cannot be decrypted. Re-enter them or restore the data-protection key ring.";
        await issueRegistry.RaiseIssueAsync(
            SecretUnreadableIssue,
            IssueSeverity.Error,
            reason,
            fixHint: "Re-enter the named secret fields, or restore the data-protection key ring that encrypted them.",
            metadata: new Dictionary<string, object?> { ["fields"] = unreadableFields.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray() },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return reason;
    }

    internal static async Task ClearUnreadableSecretsIssueAsync(Guid instanceId, PluginIssueRegistry issueRegistry, ILogger logger)
    {
        try
        {
            await issueRegistry.ClearIssueAsync(SecretUnreadableIssue, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not clear the secret_unreadable repair issue of plugin instance {InstanceId}.", instanceId);
        }
    }

    internal static Task<IPluginHostServices> CreateHostServicesAsync(
        PluginInstanceManager owner,
        Guid instanceId,
        string pluginTypeId,
        Guid repositoryId,
        PluginManifestPermissions requested,
        Guid systemUserId,
        InfrastructureDeviceEventSink eventSink,
        PluginIssueRegistry issueRegistry,
        PluginConfig? builtOn,
        IReadOnlyDictionary<string, string> config,
        IReadOnlyCollection<PluginConfigField> configSchema,
        CancellationToken cancellationToken) =>
        owner.HostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.SteadyState,
                InstanceId: instanceId,
                IdIsPluginInstance: true,
                RepositoryId: repositoryId,
                PluginTypeId: pluginTypeId,
                Requested: requested,
                SystemUserId: systemUserId,
                Logger: owner.LoggerFactory.CreateLogger($"Plugin.{pluginTypeId}.{instanceId:N}"),
                DeviceEvents: eventSink,
                IssueRegistry: issueRegistry,
                BuiltOn: builtOn,
                Config: config,
                ConfigSchema: configSchema),
            cancellationToken);
}
