using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services;

public sealed class TolerantSkipReasonConverter : JsonConverter<SkippedSceneActionReason>
{
    public const SkippedSceneActionReason Unknown = (SkippedSceneActionReason)(-1);

    public override SkippedSceneActionReason Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            && Enum.TryParse<SkippedSceneActionReason>(reader.GetString(), ignoreCase: true, out var reason)
            && Enum.IsDefined(reason)
            ? reason
            : Unknown;

    public override void Write(Utf8JsonWriter writer, SkippedSceneActionReason value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
