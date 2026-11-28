using System.Runtime.CompilerServices;
using System.Text.Json;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal static class WasmDescriptorJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly ConditionalWeakTable<PluginConfigField, object> FieldsWithUnknownType = new();

    public static bool HasUnknownType(PluginConfigField field) => FieldsWithUnknownType.TryGetValue(field, out _);

    public static WasmPluginDescriptor Parse(string json)
    {
        var wire = JsonSerializer.Deserialize<WireDescriptor>(json, Options)
                   ?? throw new JsonException("describe returned null/empty descriptor JSON.");

        return new WasmPluginDescriptor(
            wire.SchemaVersion ?? string.Empty,
            (wire.WorkflowBlocks ?? new List<WireBlock>())
                .Select(b => new WasmBlockDescriptor(
                    b.BlockTypeId ?? string.Empty,
                    b.DisplayName ?? string.Empty,
                    b.Description,
                    b.Category,
                    MapPorts(b.Inputs, b.BlockTypeId),
                    MapPorts(b.Outputs, b.BlockTypeId),
                    b.IsIdempotent))
                .ToList(),
            MapKind(wire.Kind),
            wire.DisplayName,
            wire.Description,
            wire.Category,
            MapConfigSchema(wire.ConfigSchema),
            wire.RequestedPermissions,
            wire.RequestedDeviceTypes,
            wire.RequestedHosts,
            wire.ExposesPeerCall);
    }

    private static WasmPluginKind MapKind(string? kind) =>
        (kind ?? "block").Trim().ToLowerInvariant() switch
        {
            "" or "block" => WasmPluginKind.Block,
            "notificationsink" or "notification-sink" or "notification_sink" => WasmPluginKind.NotificationSink,
            "httpendpoint" or "http-endpoint" or "http_endpoint" => WasmPluginKind.HttpEndpoint,
            "trigger" => WasmPluginKind.Trigger,
            "mqttsubscribe" or "mqtt-subscribe" or "mqtt_subscribe"
                or "mqttsubscriber" or "mqtt-subscriber" or "mqtt_subscriber" => WasmPluginKind.MqttSubscriber,
            "devicedriver" or "device-driver" or "device_driver" => WasmPluginKind.DeviceDriver,
            _ => WasmPluginKind.Unknown,
        };

    private static IReadOnlyList<PluginConfigField>? MapConfigSchema(List<WireConfigField>? fields)
    {
        if (fields is null || fields.Count == 0)
        {
            return null;
        }

        return fields.Select(MapField).ToList();
    }

    private static PluginConfigField MapField(WireConfigField wire)
    {
        var type = MapFieldType(wire.Type);
        var field = new PluginConfigField(
            wire.Name ?? string.Empty,
            wire.Label ?? wire.Name ?? string.Empty,
            type ?? PluginConfigFieldType.Text,
            wire.Required,
            wire.Sensitive,
            wire.DefaultValue,
            wire.Description);
        if (type is null)
            FieldsWithUnknownType.AddOrUpdate(field, field);
        return field;
    }

    private static PluginConfigFieldType? MapFieldType(string? type) =>
        (type ?? "text").Trim().ToLowerInvariant() switch
        {
            "" or "text" or "string" => PluginConfigFieldType.Text,
            "integer" or "number" or "int" => PluginConfigFieldType.Integer,
            "boolean" or "bool" => PluginConfigFieldType.Boolean,
            "password" or "secret" => PluginConfigFieldType.Password,
            "largetext" or "large-text" or "textarea" => PluginConfigFieldType.LargeText,
            _ => null,
        };

    private static IReadOnlyList<BlockPortDefinition> MapPorts(List<WirePort>? ports, string? blockTypeId) =>
        (ports ?? new List<WirePort>())
            .Select(p => new BlockPortDefinition(
                p.Name ?? string.Empty,
                p.DisplayName ?? string.Empty,
                ValueTypeOf(p, blockTypeId),
                p.IsRequired))
            .ToList();

    private static PortValueType ValueTypeOf(WirePort port, string? blockTypeId)
    {
        switch (port.ValueType.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                throw new JsonException(
                    $"Block '{blockTypeId}' port '{port.Name}' declares no valueType; "
                    + "it has to be the type's name, such as \"String\" or \"Device\".");

            case JsonValueKind.String:
                try
                {
                    return PortValueType.Of(port.ValueType.GetString()!);
                }
                catch (PortTypeSyntaxException ex)
                {
                    throw new JsonException(
                        $"Block '{blockTypeId}' port '{port.Name}' declares a valueType that is not a type name: {ex.Message}", ex);
                }

            default:
                throw new JsonException(
                    $"Block '{blockTypeId}' port '{port.Name}' declares valueType as {port.ValueType.ValueKind}; "
                    + "it has to be the type's name, such as \"String\" or \"Device\".");
        }
    }

    private sealed record WireDescriptor
    {
        public string? SchemaVersion { get; init; }
        public string? Kind { get; init; }
        public string? DisplayName { get; init; }
        public string? Description { get; init; }
        public string? Category { get; init; }
        public List<WireBlock>? WorkflowBlocks { get; init; }
        public List<WireConfigField>? ConfigSchema { get; init; }
        public List<string>? RequestedPermissions { get; init; }
        public List<string>? RequestedDeviceTypes { get; init; }
        public List<string>? RequestedHosts { get; init; }
        public bool ExposesPeerCall { get; init; }
    }

    private sealed record WireBlock
    {
        public string? BlockTypeId { get; init; }
        public string? DisplayName { get; init; }
        public string? Description { get; init; }
        public string? Category { get; init; }
        public List<WirePort>? Inputs { get; init; }
        public List<WirePort>? Outputs { get; init; }
        public bool IsIdempotent { get; init; }
    }

    private sealed record WirePort
    {
        public string? Name { get; init; }
        public string? DisplayName { get; init; }
        public JsonElement ValueType { get; init; }
        public bool IsRequired { get; init; }
    }

    private sealed record WireConfigField
    {
        public string? Name { get; init; }
        public string? Label { get; init; }
        public string? Type { get; init; }
        public bool Required { get; init; }
        public bool Sensitive { get; init; }
        public string? DefaultValue { get; init; }
        public string? Description { get; init; }
    }
}
