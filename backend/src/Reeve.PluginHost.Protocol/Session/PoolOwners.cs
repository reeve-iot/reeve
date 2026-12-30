using System.Globalization;

namespace Reeve.PluginHost.Protocol.Session;

public static class PoolOwners
{
    public const string Metrics = "pool:metrics";

    public static string Instance(Guid instanceId) => "instance:" + instanceId.ToString("N", CultureInfo.InvariantCulture);

    public static string Type(string pluginTypeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginTypeId);
        return "type:" + pluginTypeId.ToLowerInvariant();
    }

    public static string TypeWork(string pluginTypeId, string work) => Work(Type(pluginTypeId), work);

    public static string Work(string owner, string work)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        ArgumentException.ThrowIfNullOrEmpty(work);
        foreach (var letter in work)
        {
            if (letter is not ((>= 'a' and <= 'z') or '-'))
            {
                throw new ArgumentException("A work name holds lowercase letters and hyphens only.", nameof(work));
            }
        }

        return owner + "/" + work;
    }

    public static string Lane(Guid bindingId) => bindingId.ToString("N", CultureInfo.InvariantCulture);
}

public static class PoolWork
{
    public const string Blocks = "blocks";
    public const string Flow = "flow";
    public const string ScriptTriggers = "script-triggers";
    public const string WorkloadAnswers = "workload-answers";
}
