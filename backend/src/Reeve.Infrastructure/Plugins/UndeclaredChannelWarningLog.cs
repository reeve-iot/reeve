using System.Collections.Concurrent;
namespace Reeve.Infrastructure.Plugins;

internal sealed class UndeclaredChannelWarningLog
{
    private readonly ConcurrentDictionary<string, (string Descriptor, ConcurrentDictionary<string, byte> Warnings)> logged = new();

    internal void LogIfNew(string sourceId, string descriptor, string warningKey, Action log)
    {
        var sourceEntries = logged.AddOrUpdate(sourceId,
            _ => (descriptor, new ConcurrentDictionary<string, byte>()),
            (_, current) => current.Descriptor == descriptor
                ? current
                : (descriptor, new ConcurrentDictionary<string, byte>()));
        if (!sourceEntries.Warnings.TryAdd(warningKey, 0)) return;

        log();
    }
}
