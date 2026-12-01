using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Reeve.Adapters.Protocol.Session;

namespace Reeve.Adapters.Protocol;

/// <summary>Compile-time metadata for this package's wire records (metadata only: the fast path would resolve <c>object</c>
/// values past the reflection fallback). The scalars and collections are what such a value may hold under NativeAOT.</summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SessionEnvelope))]
[JsonSerializable(typeof(HelloFrame))]
[JsonSerializable(typeof(HelloAckFrame))]
[JsonSerializable(typeof(AckFrame))]
[JsonSerializable(typeof(ReauthFrame))]
[JsonSerializable(typeof(CloseFrame))]
[JsonSerializable(typeof(ErrorFrame))]
[JsonSerializable(typeof(SnapshotPayload))]
[JsonSerializable(typeof(AdapterCommand))]
[JsonSerializable(typeof(AdapterCommandResponse))]
[JsonSerializable(typeof(AdapterHealthMessage))]
[JsonSerializable(typeof(DiscoveredDeviceMessage))]
[JsonSerializable(typeof(DeviceStateMessage))]
[JsonSerializable(typeof(GattWriteCommand))]
[JsonSerializable(typeof(GattWriteResponse))]
[JsonSerializable(typeof(GattReadCommand))]
[JsonSerializable(typeof(GattReadResponse))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(Int128))]
[JsonSerializable(typeof(UInt128))]
[JsonSerializable(typeof(Half))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public sealed partial class AdapterProtocolJsonContext : JsonSerializerContext
{
}

internal static class AdapterProtocolJson
{
    private const string FallbackGuard =
        "Reached only when JsonSerializer.IsReflectionEnabledByDefault holds; trimmed and NativeAOT publishes turn it off.";

    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = FallbackGuard)]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = FallbackGuard)]
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        options.TypeInfoResolverChain.Add(AdapterProtocolJsonContext.Default);
        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        }

        options.MakeReadOnly();
        return options;
    }
}
