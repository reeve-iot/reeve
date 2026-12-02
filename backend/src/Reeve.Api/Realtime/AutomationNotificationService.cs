using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Automations;
using Reeve.Contracts.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.Realtime;

public sealed class AutomationNotificationService(
    IHubContext<DeviceUpdatesHub> hubContext,
    IPluginInstanceManager pluginInstanceManager) : IAutomationNotificationService
{
    public async Task SendNotificationAsync(
        Guid userId,
        string title,
        string message,
        string? level,
        CameraNotificationMedia? cameraMedia,
        CancellationToken cancellationToken = default)
    {
        var frame = new AutomationNotificationEvent(title, message, level ?? "info", DateTimeOffset.UtcNow)
        {
            CameraMedia = cameraMedia,
        };

        var targets = new List<(string Name, Func<Task> Send)>
        {
            ("the connected clients", () => hubContext.Clients.User(userId.ToString()).SendAsync("notification", frame, cancellationToken)),
        };
        targets.AddRange(pluginInstanceManager.GetOutputPlugins()
            .Select(p => (p.InstanceId, Sink: PluginCapabilities.Of<INotificationSink>(p.Plugin)))
            .Where(p => p.Sink is not null)
            .Select(p => ($"notification sink {p.InstanceId}", (Func<Task>)(() =>
                p.Sink!.SendNotificationAsync(title, message, level, userId, cancellationToken)))));

        var outcomes = await Task.WhenAll(targets.Select(async target =>
        {
            try
            {
                await target.Send();
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                return new TargetFailure(target.Name, exception);
            }
        }));

        var failures = outcomes.OfType<TargetFailure>().ToList();
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0].Exception).Throw();
        if (failures.Count > 1)
        {
            throw new AggregateException(
                $"The notification did not reach {string.Join(", ", failures.Select(f => f.Target))}.",
                failures.Select(f => f.Exception));
        }
    }

    private sealed record TargetFailure(string Target, Exception Exception);
}
