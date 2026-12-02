using System.Text.Json;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public static class FeedProbe
{
    public const string StatePrefix = "feed:";
    public const string TypedPrefix = "typed-feed:";

    public static void Subscribe(IReadOnlyDictionary<string, string> config, IPluginHostServices host, Action<string> probe)
    {
        if (!config.TryGetValue("feed", out var kind))
        {
            return;
        }

        var read = host.TryGet<IDeviceReadAccess>() ?? throw new InvalidOperationException("The fixture feed needs the devices read facade.");
        switch (kind)
        {
            case "state":
                read.StateFeed.Subscribe((snapshot, _) =>
                {
                    probe($"{StatePrefix}{snapshot.SourceId}:{snapshot.StateJson}");
                    return Task.CompletedTask;
                });
                break;
            case "typed":
                read.TypedStateFeed.Subscribe((snapshot, _) =>
                {
                    probe($"{TypedPrefix}{snapshot.SourceId}:{snapshot.DeviceType}:{JsonSerializer.Serialize(snapshot.Properties, JsonSerializerOptions.Web)}");
                    return Task.CompletedTask;
                });
                break;
            default:
                throw new InvalidOperationException($"The fixture has no feed {kind}.");
        }
    }
}
