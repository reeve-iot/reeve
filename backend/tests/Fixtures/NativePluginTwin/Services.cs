using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginNative;

namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private readonly Dictionary<string, IPluginConnectionLease> leases = [];

    private Task<string>? ServiceAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "scenes.list" => AnswerAsync(ScenesAsync(cancellationToken)),
        "scenes.activate" => AnswerAsync(Service<ISceneControlAccess>(NativeServices.Scenes).WithSceneServiceAsync(
            (scenes, ct) => scenes.ActivateSceneAsync(NativeJson.Read<SceneIdRequest>(request).SceneId, ct), cancellationToken)),
        "push.list" => AnswerAsync(PushDevicesAsync(NativeJson.Read<UserIdRequest>(request).UserId, cancellationToken)),
        "push.delete" => AnswerAsync(Service<IPushDeviceAccess>(NativeServices.PushDevices).DeletePushDeviceAsync(NativeJson.Read<PushDeleteRequest>(request).PushDeviceId, cancellationToken)),
        "oauth.tokens" => AnswerAsync(TokensAsync(NativeJson.Read<InstanceIdRequest>(request).InstanceId, cancellationToken)),
        "issue.raise" => AnswerAsync(host.IssueRegistry.RaiseIssueAsync(NativeJson.Read<IssueReport>(request), cancellationToken)),
        "issue.clear" => AnswerAsync(ClearAsync(NativeJson.Read<IssueClearRequest>(request), cancellationToken)),
        "audit.write" => AnswerAsync(AuditAsync(NativeJson.Read<AuditWriteRequest>(request), cancellationToken)),
        "egress.proxy" or "tls.accepted" or "tls.rejected" => Task.FromResult(Service<IHttpEgress>(NativeServices.HttpEgress).ToString()!),
        "tls.trust" => Task.FromResult(Service<IHostTlsTrust>(NativeServices.TlsTrust).ToString()!),
        "metrics.report" => AnswerAsync(MeasureAsync(NativeJson.Read<MetricsReportRequest>(request))),
        _ => OutputAsync(operation, request, cancellationToken) ?? ConnectionAsync(operation, request, cancellationToken),
    };

    private Task<string>? OutputAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "notify.outputs" => AnswerAsync(Task.FromResult(new NotifyOutputsResponse([.. Outputs().Select(Described)]))),
        "notify.send" => AnswerAsync(NotifyAsync(NativeJson.Read<NotifySendRequest>(request), cancellationToken)),
        "notify.test" => AnswerAsync(TestAsync(NativeJson.Read<NotifySendRequest>(request), cancellationToken)),
        _ => null,
    };

    private Task<string>? ConnectionAsync(string operation, string request, CancellationToken cancellationToken) => operation switch
    {
        "connection.acquire" => AnswerAsync(AcquireAsync(NativeJson.Read<ConnectionResourceRequest>(request).ResourceId, cancellationToken)),
        "connection.is_owned" => AnswerAsync(IsOwnedAsync(NativeJson.Read<ConnectionResourceRequest>(request).ResourceId, cancellationToken)),
        "connection.release" => AnswerAsync(ReleaseAsync(NativeJson.Read<ConnectionResourceRequest>(request).ResourceId)),
        "connection.command" => AnswerAsync(CommandHolderAsync(NativeJson.Read<ConnectionCommandRequest>(request), cancellationToken)),
        "connection.resync" => AnswerAsync(Service<IPluginConnectionOwnership>(NativeServices.ConnectionOwnership)
            .TriggerResyncOnHolderAsync(NativeJson.Read<ConnectionResourceRequest>(request).ResourceId, cancellationToken)),
        _ => null,
    };

    private async Task<SceneListResponse> ScenesAsync(CancellationToken cancellationToken) =>
        new([.. await Service<ISceneControlAccess>(NativeServices.Scenes).WithSceneServiceAsync((scenes, ct) => scenes.GetScenesAsync(ct), cancellationToken)]);

    private async Task<PushListResponse> PushDevicesAsync(Guid userId, CancellationToken cancellationToken) =>
        new(await Service<IPushDeviceAccess>(NativeServices.PushDevices).GetPushDevicesAsync(userId, cancellationToken));

    private async Task<OAuthTokensResponse> TokensAsync(Guid ofInstance, CancellationToken cancellationToken) =>
        new(await Service<IOAuthClientTokenAccess>(NativeServices.OAuthTokens).GetAsync(ofInstance, cancellationToken));

    private Task ClearAsync(IssueClearRequest issue, CancellationToken cancellationToken) =>
        host.IssueRegistry.ClearIssueAsync(issue.Code, issue.Subject, cancellationToken);

    private Task AuditAsync(AuditWriteRequest entry, CancellationToken cancellationToken) =>
        host.AuditSink.WriteAsync(entry.Action, entry.EntityType, entry.EntityId, entry.ActorUserId, entry.Metadata, cancellationToken);

    private IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> Outputs() => host.TryGet<IOutputPluginLocator>()!.GetOutputPlugins();

    private static NotifyOutput Described((Guid InstanceId, IOutputPlugin Plugin) output)
    {
        var state = output.Plugin.GetHealth();
        return new NotifyOutput(output.InstanceId, output.Plugin is INotificationSink, new HealthReport(state.Status, state.Message, state.CheckedAtUtc));
    }

    private INotificationSink Sink(Guid outputId) =>
        Outputs().FirstOrDefault(output => output.InstanceId == outputId).Plugin as INotificationSink
        ?? throw new InvalidOperationException($"No running output instance {outputId} of this plugin takes notifications.");

    private Task NotifyAsync(NotifySendRequest notification, CancellationToken cancellationToken) =>
        Sink(notification.InstanceId).SendNotificationAsync(notification.Title, notification.Message, notification.Level, notification.UserId, cancellationToken);

    private async Task<NotificationTestResponse> TestAsync(NotifySendRequest notification, CancellationToken cancellationToken) =>
        new([.. await Sink(notification.InstanceId).TestNotificationAsync(notification.Title, notification.Message, notification.Level, notification.UserId, cancellationToken)]);

    private async Task<ConnectionHeldResponse> AcquireAsync(string resourceId, CancellationToken cancellationToken)
    {
        var lease = await Service<IPluginConnectionOwnership>(NativeServices.ConnectionOwnership).TryAcquireAsync(resourceId, cancellationToken);
        if (lease is null)
        {
            return new ConnectionHeldResponse(false);
        }

        leases.Add(resourceId, lease);
        lease.Lost.Register(() =>
        {
            if (leases.Remove(resourceId))
            {
                host.Logger.LogInformation("Lost {ResourceId}", resourceId);
            }
        });
        return new ConnectionHeldResponse(true);
    }

    private async Task<ConnectionHeldResponse> IsOwnedAsync(string resourceId, CancellationToken cancellationToken) =>
        new(leases.TryGetValue(resourceId, out var lease) && await lease.IsStillOwnedAsync(cancellationToken));

    private async Task ReleaseAsync(string resourceId)
    {
        if (leases.Remove(resourceId, out var lease))
        {
            await lease.DisposeAsync();
        }
    }

    private Task CommandHolderAsync(ConnectionCommandRequest sent, CancellationToken cancellationToken)
    {
        var ownership = Service<IPluginConnectionOwnership>(NativeServices.ConnectionOwnership);
        return sent.Command is { } command
            ? ownership.SendDeviceCommandToHolderAsync(sent.ResourceId, sent.SourceId, command, cancellationToken)
            : ownership.SendDeviceCommandToHolderAsync(sent.ResourceId, sent.SourceId, sent.CommandName!, sent.PayloadJson!, cancellationToken);
    }
}
