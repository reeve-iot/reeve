using System.Buffers;
using System.Text;
using System.Text.Json;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Application.Automations;

public static class DeclaredWorkflowInputs
{
    public static string? Keep(string? publishedInputParametersJson, string? automationInputParametersJson)
    {
        if (publishedInputParametersJson is null || string.IsNullOrWhiteSpace(automationInputParametersJson)
            || !CanvasSignature.TryRead(publishedInputParametersJson, null, out var signature, out _))
            return automationInputParametersJson;

        try
        {
            using var document = JsonDocument.Parse(automationInputParametersJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return automationInputParametersJson;

            var declared = signature!.Inputs.Select(input => input.Name).ToHashSet(StringComparer.Ordinal);
            var members = document.RootElement.EnumerateObject().ToArray();
            var kept = members.Where(member => declared.Contains(member.Name)).ToArray();
            return kept.Length == members.Length ? automationInputParametersJson : Write(kept);
        }
        catch (JsonException)
        {
            return automationInputParametersJson;
        }
    }

    private static string Write(IEnumerable<JsonProperty> members)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var member in members)
            {
                writer.WritePropertyName(member.Name);
                writer.WriteRawValue(member.Value.GetRawText());
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
