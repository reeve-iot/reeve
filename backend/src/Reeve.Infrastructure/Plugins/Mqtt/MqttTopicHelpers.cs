using System.Security.Cryptography;
using System.Text;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Plugins.Mqtt;

internal static class MqttTopicHelpers
{
    public static string BuildClientId(string replicaId, Guid instanceId, string role) =>
        $"{replicaId}-{instanceId:N}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(role)))[..8]}";

    public static string BuildSubscribeFilter(MqttConsumeMode mode, string role, string topicFilter) =>
        mode == MqttConsumeMode.SharedAcrossReplicas
            ? $"$share/reeve-{role}/{topicFilter}"
            : topicFilter;

    public static int ToQosLevel(MqttReliability reliability) => (int)reliability;

    public static bool TopicMatches(string topicFilter, string topic)
    {
        if (topicFilter is null || topic is null)
        {
            return false;
        }

        topicFilter = StripSharePrefix(topicFilter);

        return TopicMatches(topicFilter.Split('/'), topic.AsSpan());
    }

    internal static bool TopicMatches(string[] filterLevels, ReadOnlySpan<char> topic)
    {
        var offset = 0;
        var hasTopicLevel = true;

        for (var i = 0; i < filterLevels.Length; i++)
        {
            var f = filterLevels[i];

            if (f == "#")
            {
                if (i != filterLevels.Length - 1)
                {
                    return false;
                }
                if (i == 0 && topic.Length > 0 && topic[0] == '$')
                {
                    return false;
                }
                return true;
            }

            if (!TryReadLevel(topic, ref offset, ref hasTopicLevel, out var topicLevel))
            {
                return false;
            }

            if (f == "+")
            {
                if (i == 0 && topicLevel.Length > 0 && topicLevel[0] == '$')
                {
                    return false;
                }
                continue;
            }

            if (!topicLevel.Equals(f.AsSpan(), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return !hasTopicLevel;
    }

    private static bool TryReadLevel(ReadOnlySpan<char> topic, ref int offset, ref bool hasLevel, out ReadOnlySpan<char> level)
    {
        if (!hasLevel)
        {
            level = default;
            return false;
        }

        var remaining = topic[offset..];
        var slash = remaining.IndexOf('/');
        level = slash < 0 ? remaining : remaining[..slash];
        if (slash < 0)
        {
            offset = topic.Length;
            hasLevel = false;
        }
        else
        {
            offset += slash + 1;
        }
        return true;
    }

    public static int DefaultBrokerPort(bool useTls) => useTls ? 8883 : 1883;

    public static int ResolvePort(int? port, bool useTls) => port ?? DefaultBrokerPort(useTls);

    public static (string Host, int Port) ResolveBroker(MqttConnectionOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
        return (options.Host, ResolvePort(options.Port, options.UseTls));
    }

    public static string StripSharePrefix(string filter)
    {
        const string sharePrefix = "$share/";
        if (!filter.StartsWith(sharePrefix, StringComparison.Ordinal))
        {
            return filter;
        }

        var afterShare = filter[sharePrefix.Length..];
        var slash = afterShare.IndexOf('/');
        return slash >= 0 ? afterShare[(slash + 1)..] : filter;
    }
}
