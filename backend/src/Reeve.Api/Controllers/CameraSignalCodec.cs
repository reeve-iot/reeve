using Reeve.Application.Cameras.MediaPlane;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Contracts.Serialization;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.Controllers;

internal static class CameraSignalCodec
{
    private const string IceServersType = "ice-servers";

    private static readonly JsonSerializerOptions Wire =
        new(JsonSerializerOptionsDefaults.CanonicalWire)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

    public static string FormatIceServers(ViewerIceServers? viewerIceServers = null) => JsonSerializer.Serialize(
        new IceServersMessage(IceServersType, viewerIceServers?.IceServers ?? [], viewerIceServers?.IceTransportPolicy ?? "all"),
        Wire);

    public static ViewerIceOutcome? ParseOutcome(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != "outcome")
            {
                return null;
            }

            var result = Text(root, "result") switch
            {
                "connected" => ViewerIceResult.Connected,
                "fell-back" => ViewerIceResult.FellBack,
                "no-fallback" => ViewerIceResult.NoFallback,
                _ => (ViewerIceResult?)null,
            };
            if (result is null)
            {
                return null;
            }

            var pairText = Text(root, "pair");
            var pair = pairText switch
            {
                null => (ViewerIcePair?)null,
                "lan" => ViewerIcePair.Lan,
                "public-port" => ViewerIcePair.PublicPort,
                "stun" => ViewerIcePair.Stun,
                "relay" => ViewerIcePair.Relay,
                _ => (ViewerIcePair?)null,
            };
            var pairWasProvided = root.TryGetProperty("pair", out var pairValue);
            if (pairWasProvided && (pairValue.ValueKind != JsonValueKind.String || pair is null)
                || result != ViewerIceResult.Connected && pairWasProvided)
            {
                return null;
            }

            bool? iceConnected = root.TryGetProperty("iceConnected", out var value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value.GetBoolean() : null;
            return new ViewerIceOutcome(result.Value, pair, iceConnected);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static string FormatKeepAlive() => """{"type":"keepalive"}""";

    public static string Format(CameraSignal signal) => JsonSerializer.Serialize(
        new SignalMessage(
            Name(signal.Kind),
            signal.Sdp,
            signal.Candidate,
            signal.SdpMid,
            signal.SdpMLineIndex,
            signal.Reason,
            signal.Kind == CameraSignalKind.Answer ? signal.Via ?? CameraAnswerVia.Camera : null),
        Wire);

    public static CameraSignal? Parse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (Kind(Text(root, "type")) is not { } kind)
            {
                return null;
            }

            var sdp = Text(root, "sdp");
            var candidate = Text(root, "candidate");
            var signal = new CameraSignal(
                kind, sdp, candidate, Text(root, "sdpMid"), Index(root), Text(root, "reason"));

            return kind switch
            {
                CameraSignalKind.Offer or CameraSignalKind.Answer => sdp is null ? null : signal,
                CameraSignalKind.Candidate => IsCandidateLine(candidate) ? signal : null,
                _ => signal,
            };
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static CameraSignalKind? Kind(string? type) => type switch
    {
        "offer" => CameraSignalKind.Offer,
        "answer" => CameraSignalKind.Answer,
        "candidate" => CameraSignalKind.Candidate,
        "end" => CameraSignalKind.End,
        _ => null,
    };

    private static string Name(CameraSignalKind kind) => kind switch
    {
        CameraSignalKind.Offer => "offer",
        CameraSignalKind.Answer => "answer",
        CameraSignalKind.Candidate => "candidate",
        _ => "end",
    };

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static int? Index(JsonElement root) =>
        root.TryGetProperty("sdpMLineIndex", out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var index)
            ? index
            : null;

    private static bool IsCandidateLine(string? candidate) =>
        candidate is { Length: <= 1024 } && candidate.AsSpan().IndexOfAny('\r', '\n') < 0;

    private sealed record IceServersMessage(
        string Type, IReadOnlyList<RTCIceServer> IceServers, string IceTransportPolicy);

    private sealed record SignalMessage(
        string Type, string? Sdp, string? Candidate, string? SdpMid, int? SdpMLineIndex, string? Reason,
        string? Via);
}
