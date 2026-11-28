using System.Text.Json;

namespace Reeve.PluginDev.Observe;

internal sealed record ObserveFrame(string Kind, string MessageId, long ReceivedAtMs, string PayloadJson);

internal sealed class ObserveFramesException(string message) : Exception(message);

internal static class ObserveFrames
{
    public const long FirstReceivedAtMs = 1_726_531_200_000;

    public static IReadOnlyList<ObserveFrame> Read(string path)
    {
        var frames = new List<ObserveFrame>();
        var lineNumber = 0;
        foreach (var line in File.ReadLines(path))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            frames.Add(Parse(line, lineNumber, frames.Count));
        }

        if (frames.Count == 0) throw new ObserveFramesException($"No frames found in {path}.");
        return frames;
    }

    private static ObserveFrame Parse(string line, int lineNumber, int index)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ObserveFramesException($"Line {lineNumber} is not valid JSON: {ex.Message}");
        }

        if (root.ValueKind != JsonValueKind.Object)
            throw new ObserveFramesException($"Line {lineNumber} is not a JSON object.");

        var kind = root.TryGetProperty("kind", out var k) ? k.GetString() : null;
        if (string.IsNullOrWhiteSpace(kind))
            throw new ObserveFramesException($"Line {lineNumber} has no \"kind\".");

        var payload = root.TryGetProperty("payload", out var p) ? p.GetRawText()
            : root.TryGetProperty("payloadJson", out var pj) && pj.ValueKind == JsonValueKind.String ? pj.GetString()
            : null;
        if (payload is null)
            throw new ObserveFramesException($"Line {lineNumber} has neither \"payload\" nor \"payloadJson\".");

        var messageId = root.TryGetProperty("messageId", out var m) ? m.GetString() : null;
        var receivedAtMs = root.TryGetProperty("receivedAtMs", out var r) && r.TryGetInt64(out var ms)
            ? ms
            : FirstReceivedAtMs + index;

        return new ObserveFrame(kind, string.IsNullOrWhiteSpace(messageId) ? $"m{index + 1}" : messageId, receivedAtMs, payload);
    }
}
