using System.Diagnostics.CodeAnalysis;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolSettingsStore(Guid instanceId, HostCalls calls) : IIntegrationSettingsStore
{
    private const string ValueType = "A setting value is carried by the metadata of its own type.";

    public async Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid targetInstanceId, CancellationToken cancellationToken = default)
    {
        var answer = await calls.CallAsync(
            SettingsTargets.ConfigGet,
            new SettingsConfigGetRequest(instanceId, targetInstanceId),
            PoolPluginJson.Default.SettingsConfigGetRequest,
            PoolPluginJson.Default.SettingsConfigResponse,
            cancellationToken).ConfigureAwait(false);
        return answer.Config;
    }

    public Task SaveInstanceConfigAsync(
        Guid targetInstanceId,
        IReadOnlyDictionary<string, string> config,
        IEnumerable<string>? sensitiveFieldNames,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return calls.CallAsync(
            SettingsTargets.ConfigSave,
            new SettingsConfigSaveRequest(instanceId, targetInstanceId, config, sensitiveFieldNames?.ToList(), updatedAtUtc),
            PoolPluginJson.Default.SettingsConfigSaveRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
    }

    public Task DeleteInstanceConfigAsync(Guid targetInstanceId, CancellationToken cancellationToken = default) =>
        calls.CallAsync(
            SettingsTargets.ConfigDelete,
            new SettingsConfigDeleteRequest(instanceId, targetInstanceId),
            PoolPluginJson.Default.SettingsConfigDeleteRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);

    [RequiresUnreferencedCode(ValueType)]
    [RequiresDynamicCode(ValueType)]
    public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationKey);
        ArgumentNullException.ThrowIfNull(settingKey);
        return calls.CallAsync(
            SettingsTargets.ValueSave,
            () => new SettingsValueSaveRequest(instanceId, integrationKey, settingKey, PluginValues.ToElement<TValue>(value), updatedAtUtc),
            PoolPluginJson.Default.SettingsValueSaveRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
    }

    [RequiresUnreferencedCode(ValueType)]
    [RequiresDynamicCode(ValueType)]
    public async Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationKey);
        ArgumentNullException.ThrowIfNull(settingKey);
        var answer = await calls.CallAsync(
            SettingsTargets.ValueGet,
            new SettingsValueGetRequest(instanceId, integrationKey, settingKey),
            PoolPluginJson.Default.SettingsValueGetRequest,
            PoolPluginJson.Default.SettingsValueResponse,
            cancellationToken).ConfigureAwait(false);
        if (answer.Value is not { } element)
        {
            return default;
        }

        try
        {
            return PluginValues.FromElement<TValue>(element);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, SettingsTargets.ValueGet);
        }
    }
}
