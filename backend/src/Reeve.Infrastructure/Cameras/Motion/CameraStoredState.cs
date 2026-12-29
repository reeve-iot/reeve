using System.Text.Json;

namespace Reeve.Infrastructure.Cameras.Motion;

internal readonly record struct CameraStoredState(bool HadState, bool Moving, CameraPtzMembers Ptz)
{
    public static CameraStoredState Read(string? typedStateJson)
    {
        if (typedStateJson is null)
        {
            return default;
        }

        using var document = JsonDocument.Parse(typedStateJson);
        var state = document.RootElement;
        return state.ValueKind != JsonValueKind.Object
            ? new CameraStoredState(HadState: true, Moving: false, default)
            : new CameraStoredState(
                HadState: true,
                IsMoving(state),
                new CameraPtzMembers(
                    NumberOf(state, "pan"),
                    NumberOf(state, "tilt"),
                    NumberOf(state, "zoom"),
                    TextOf(state, "ptzPreset"),
                    FlagOf(state, "ptzMoving")));
    }

    private static bool IsMoving(JsonElement state) =>
        state.TryGetProperty("motion", out var motion)
        && (motion.ValueKind == JsonValueKind.True || motion.ValueKind == JsonValueKind.String && motion.ValueEquals("true"));

    private static double? NumberOf(JsonElement state, string name) =>
        state.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.Number ? member.GetDouble() : null;

    private static string? TextOf(JsonElement state, string name) =>
        state.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;

    private static bool? FlagOf(JsonElement state, string name) =>
        state.TryGetProperty(name, out var member) && member.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? member.GetBoolean()
            : null;
}
