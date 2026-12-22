using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Live;

public sealed partial class ConfigChanges(
    IEnumerable<IConfigSnapshot> snapshots, IClusterBus bus, TimeProvider time, ILogger<ConfigChanges> logger) : IConfigChanges
{
    private static readonly TimeSpan ReloadWait = TimeSpan.FromSeconds(5);

    public async Task PublishAsync(ConfigGroup group, CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(snapshots.Where(snapshot => snapshot.Group == group).Select(snapshot => snapshot.ReloadAsync(ct)))
                .WaitAsync(ReloadWait, time, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReloadMissed(logger, exception, group);
        }

        await bus.PublishAsync(ClusterChannels.ConfigurationChanged, group.ToString(), CancellationToken.None).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The configuration group {Group} was saved, but this replica did not wait for its reload; the change applies here with the next load.")]
    private static partial void LogReloadMissed(ILogger logger, Exception exception, ConfigGroup group);
}
