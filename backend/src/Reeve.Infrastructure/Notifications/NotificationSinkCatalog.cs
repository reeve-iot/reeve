using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Notifications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Notifications;

public sealed class NotificationSinkCatalog(IServiceScopeFactory scopes, IPluginInstanceManager plugins) : INotificationSinkCatalog
{
    private readonly ConcurrentDictionary<Guid, bool> remembered = new();

    public async Task<IReadOnlyList<NotificationSinkEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        var running = await RememberRunningAsync(cancellationToken).ConfigureAwait(false);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var sinks = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.IsEnabled && instance.IsNotificationSink)
            .OrderBy(instance => instance.DisplayName)
            .Select(instance => new { instance.Id, instance.DisplayName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. sinks.Select(sink => new NotificationSinkEntry(sink.Id, sink.DisplayName, running.Contains(sink.Id)))];
    }

    internal async Task<IReadOnlySet<Guid>> RememberRunningAsync(CancellationToken cancellationToken)
    {
        var running = plugins.GetOutputPlugins().Where(pair => PluginCapabilities.Has<INotificationSink>(pair.Plugin))
            .Select(pair => pair.InstanceId).ToHashSet();
        var unseen = running.Where(id => !remembered.ContainsKey(id)).ToArray();
        if (unseen.Length == 0) return running;

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginInstances
            .Where(instance => unseen.Contains(instance.Id) && !instance.IsNotificationSink)
            .ExecuteUpdateAsync(set => set.SetProperty(instance => instance.IsNotificationSink, true), cancellationToken)
            .ConfigureAwait(false);
        foreach (var id in unseen) remembered.TryAdd(id, true);
        return running;
    }
}
