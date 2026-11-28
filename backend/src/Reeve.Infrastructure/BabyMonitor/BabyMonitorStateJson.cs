using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Application.BabyMonitor.Evaluation;

namespace Reeve.Infrastructure.BabyMonitor;

public static class BabyMonitorStateJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();
    public static string Serialize(BabyMonitorStoredState state) => JsonSerializer.Serialize(state, Options);
    public static BabyMonitorStoredState? TryDeserialize(string? json)
    {
        if (json is null) return null;
        try
        {
            var state = JsonSerializer.Deserialize<BabyMonitorStoredState>(json, Options);
            if (state?.Health is { Availability: null } or { Picture: null }) state = state with { Health = null };
            return state?.SchemaVersion == BabyMonitorStoredState.CurrentSchemaVersion
                && state.Machine is not null
                && state.Machine.RecentDetections is not null
                && state.Cursor is not null
                && state.Recent is not null
                && state.Recent.All(item => item is not null)
                && (state.Machine.Episode is not { } episode || Enum.IsDefined(episode.Trigger))
                ? state : null;
        }
        catch (JsonException) { return null; }
    }
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
