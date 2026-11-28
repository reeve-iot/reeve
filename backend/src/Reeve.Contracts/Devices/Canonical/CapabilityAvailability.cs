using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>The single options instance for the persisted <c>capability_descriptor_json</c> column, shared by
/// writer and reader. It re-adds numeric enum converters so STORAGE stays ordinal while the wire form is a string.</summary>
public static class CapabilityDescriptorSerialization
{
    /// <summary>The shared (de)serialisation options for the per-source capability availability descriptor.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    internal static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));

    private const string FallbackGuard =
        "Reached only when JsonSerializer.IsReflectionEnabledByDefault holds; trimmed and NativeAOT publishes turn it off.";

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = FallbackGuard)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = FallbackGuard)]
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters =
            {
                new NumericEnumConverter<DeviceType>(),
                new NumericEnumConverter<CapabilityKind>(),
            },
        };
        options.TypeInfoResolverChain.Add(CapabilityDescriptorJsonContext.Default);
        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        }

        options.MakeReadOnly();
        return options;
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    Converters = [typeof(NumericEnumConverter<DeviceType>), typeof(NumericEnumConverter<CapabilityKind>)])]
[JsonSerializable(typeof(CapabilityAvailabilityDescriptor))]
[JsonSerializable(typeof(CapabilityAvailability))]
[JsonSerializable(typeof(DeviceType))]
internal sealed partial class CapabilityDescriptorJsonContext : JsonSerializerContext;

internal sealed class NumericEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    private static readonly bool UsesInt32Storage = Enum.GetUnderlyingType(typeof(T)) == typeof(int);

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
            {
                var n = reader.GetInt32();
                if (UsesInt32Storage)
                {
                    var parsed = Unsafe.As<int, T>(ref n);
                    if (!Enum.IsDefined(parsed))
                    {
                        throw new JsonException($"{n} is not a defined {typeof(T).Name}.");
                    }

                    return parsed;
                }

                if (!Enum.IsDefined(typeof(T), n))
                {
                    throw new JsonException($"{n} is not a defined {typeof(T).Name}.");
                }

                return (T)Enum.ToObject(typeof(T), n);
            }
            case JsonTokenType.String:
            {
                var raw = reader.GetString();
                if (raw is not null && Enum.TryParse<T>(raw, ignoreCase: true, out var parsed))
                {
                    return parsed;
                }

                throw new JsonException($"Unable to convert \"{raw}\" to enum {typeof(T).Name}.");
            }
            default:
                throw new JsonException(
                    $"Unexpected token {reader.TokenType} when reading enum {typeof(T).Name}.");
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (UsesInt32Storage)
        {
            writer.WriteNumberValue(Unsafe.As<T, int>(ref value));
            return;
        }

        writer.WriteNumberValue(Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>One entry in a per-instance descriptor: the device HAS this canonical capability, with its value-kind,
/// controllability, label and instance constraints. Constraint fields apply only to the matching Kind.</summary>
public sealed record CapabilityAvailability(
    string Key,
    CapabilityKind Kind,
    bool Controllable,
    string Label,
    IReadOnlyList<string>? AllowedTokens = null,
    string? Unit = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    IReadOnlyList<ChannelLabel>? ChannelLabels = null,
    bool IsCritical = false)
{
    /// <summary>Channel descriptors for a capability of kind Channel.</summary>
    public IReadOnlyList<ChannelDeclaration>? Channels { get; init; }

    /// <summary>Per-option metadata, each keyed by a token already in <see cref="AllowedTokens"/>.</summary>
    public IReadOnlyList<CapabilityOption>? Options { get; init; }
}

/// <summary>A plugin-assigned channel identity and its user-facing label.</summary>
/// <remarks>The number is opaque, plugin-assigned, unique within a device, stable for the channel's lifetime, and never reused for another SourceId.</remarks>
public sealed record ChannelDeclaration(int Number, string? SourceId, string Label, bool Controllable = true);

/// <summary>One option's metadata. <see cref="SourceId"/> is the source's own stable identity for the option, opaque
/// to core; <see cref="Semantics"/> are tokens from the vocabulary <c>CanonicalOptionSemantics</c> declares for the key.</summary>
public sealed record CapabilityOption(
    string Token,
    string? SourceId = null,
    IReadOnlyList<string>? Semantics = null);

/// <summary>A channel's index and display label. <see cref="ChannelDeclaration"/> adds the channel's stable identity.</summary>
public sealed record ChannelLabel(int Index, string Label);

/// <summary>The per-instance capability availability descriptor. The frontend renders STRICTLY from this list: a
/// capability absent here is neither rendered nor controlled, whatever the typed record defines.</summary>
public sealed record CapabilityAvailabilityDescriptor(
    DeviceType DeviceType,
    IReadOnlyList<CapabilityAvailability> Capabilities);

/// <summary>Deserializes a capability descriptor, tolerating unknown capability kinds by skipping unreadable
/// capabilities. Unknown kinds are those a newer replica wrote but this build does not define.</summary>
public static class CapabilityAvailabilityDescriptorDeserializer
{
    /// <summary>Deserializes a capability descriptor with forward compatibility: skips capabilities with unknown kinds,
    /// returns null only if the document is unparseable or empty, never throws from Read.</summary>
    public static CapabilityAvailabilityDescriptor? DeserializeLenient(JsonDocument? descriptorJson)
    {
        if (descriptorJson is null)
        {
            return null;
        }

        try
        {
            return descriptorJson.Deserialize(CapabilityDescriptorSerialization.Info<CapabilityAvailabilityDescriptor>());
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return DeserializeSkippingUnreadableCapabilities(descriptorJson);
        }
    }

    private static CapabilityAvailabilityDescriptor? DeserializeSkippingUnreadableCapabilities(JsonDocument descriptorJson)
    {
        try
        {
            var root = descriptorJson.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("deviceType", out var deviceTypeElement))
            {
                return null;
            }

            var deviceType = deviceTypeElement.Deserialize(CapabilityDescriptorSerialization.Info<DeviceType>());

            var capabilities = new List<CapabilityAvailability>();
            var declared = 0;
            if (root.TryGetProperty("capabilities", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in list.EnumerateArray())
                {
                    declared++;
                    try
                    {
                        if (element.Deserialize(CapabilityDescriptorSerialization.Info<CapabilityAvailability>()) is { } capability)
                        {
                            capabilities.Add(capability);
                        }
                    }
                    catch (Exception ex) when (IsUnreadable(ex))
                    {
                    }
                }
            }

            return declared > 0 && capabilities.Count == 0
                ? null
                : new CapabilityAvailabilityDescriptor(deviceType, capabilities);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    private static bool IsUnreadable(Exception ex) =>
        ex is JsonException or NotSupportedException;
}

/// <summary>Helper methods for declared channel numbers.</summary>
public static class DeclaredChannelNumbersHelper
{
    /// <summary>Extracts the declared channel numbers from a capability, preferring Channels over ChannelLabels.</summary>
    public static IReadOnlySet<int>? GetDeclaredNumbers(CapabilityAvailability capability)
    {
        if (capability.Channels is { Count: > 0 } channels)
        {
            return channels.Select(channel => channel.Number).ToHashSet();
        }
        if (capability.ChannelLabels is { Count: > 0 } labels)
        {
            return labels.Select(channel => channel.Index).ToHashSet();
        }
        return null;
    }
}
