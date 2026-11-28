using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal sealed class WasmMqttBrokerNotNamedException(string plugin)
    : InvalidOperationException(
        $"WASM plugin '{plugin}' holds '{PluginPermissions.MqttOutbound}', so its instance configuration must name "
        + "the broker in 'Host'.");

internal static class WasmMqttSessions
{
    public static Func<MqttConnectionOptions, IMqttConnection>? Granted(IPluginHostServices host, string plugin)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.TryGet<IMqttEgress>() is not { } egress) return null;
        return options => string.IsNullOrWhiteSpace(options.Host)
            ? throw new WasmMqttBrokerNotNamedException(plugin)
            : egress.CreateMqttConnection(options);
    }

    public static string MissingGrant(string kind, string pluginTypeId) =>
        $"WASM {kind} plugin '{pluginTypeId}' requires the '{PluginPermissions.MqttOutbound}' permission grant.";
}
