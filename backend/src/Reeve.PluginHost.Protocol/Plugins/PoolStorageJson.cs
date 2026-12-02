using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Plugins;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, Converters = [typeof(Base64UrlBytesConverter)])]
[JsonSerializable(typeof(StorageKeyRequest))]
[JsonSerializable(typeof(StorageFlagResponse))]
[JsonSerializable(typeof(StorageMetadataWire))]
[JsonSerializable(typeof(StorageMetadataResponse))]
[JsonSerializable(typeof(StorageLimitsResponse))]
[JsonSerializable(typeof(StoragePutRequest))]
[JsonSerializable(typeof(StorageHandleRequest))]
[JsonSerializable(typeof(StorageReadOpenResponse))]
[JsonSerializable(typeof(StorageChunkResponse))]
[JsonSerializable(typeof(StorageWriteOpenRequest))]
[JsonSerializable(typeof(StorageWriteOpenResponse))]
[JsonSerializable(typeof(StorageWriteChunkRequest))]
[JsonSerializable(typeof(StorageListOpenRequest))]
[JsonSerializable(typeof(StorageListResponse))]
public sealed partial class PoolStorageJson : JsonSerializerContext;

internal sealed class Base64UrlBytesConverter : JsonConverter<byte[]>
{
    public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("Bytes are carried as base64url text.");
        }

        var text = reader.GetString()!;
        try
        {
            return Base64Url.DecodeFromChars(text);
        }
        catch (FormatException exception)
        {
            throw new JsonException("The bytes are not valid base64url text.", exception);
        }
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Base64Url.EncodeToString(value));
}
