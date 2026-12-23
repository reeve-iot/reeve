using Reeve.PluginAbstractions;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class OutputOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.NotifyOutputs, (host, _, token) => Task.Run(() => new NotifyOutputsResponse([.. Outputs(host).Select(Described)]), token));
        operations.Handle(NativeOperations.NotifySend, async (host, request, token) =>
        {
            var sink = await SinkAsync(host, request.InstanceId, token).ConfigureAwait(false);
            await sink.SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId, token).ConfigureAwait(false);
        });
        operations.Handle(NativeOperations.NotifyTest, async (host, request, token) =>
        {
            var sink = await SinkAsync(host, request.InstanceId, token).ConfigureAwait(false);
            return new NotificationTestResponse([.. await sink.TestNotificationAsync(request.Title, request.Message, request.Level, request.UserId, token).ConfigureAwait(false)]);
        });
    }

    private static IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> Outputs(NativeHost host) =>
        host.Services.TryGet<IOutputPluginLocator>()!.GetOutputPlugins();

    private static NotifyOutput Described((Guid InstanceId, IOutputPlugin Plugin) output)
    {
        var health = output.Plugin.GetHealth();
        return new NotifyOutput(output.InstanceId, SinkOf(output.Plugin) is not null, new HealthReport(health.Status, health.Message, health.CheckedAtUtc));
    }

    private static async Task<INotificationSink> SinkAsync(NativeHost host, Guid instanceId, CancellationToken cancellationToken)
    {
        var outputs = await Task.Run(() => Outputs(host), cancellationToken).ConfigureAwait(false);
        return outputs.Where(output => output.InstanceId == instanceId).Select(output => SinkOf(output.Plugin)).SingleOrDefault()
            ?? throw new InvalidOperationException($"No running output instance {instanceId} of this plugin takes notifications.");
    }

    private static INotificationSink? SinkOf(object output) =>
        output is NativePlugin { TakesNotifications: false } ? null : output as INotificationSink;
}

internal sealed partial class NativePlugin
{
    public bool TakesNotifications => type.Answers(NativeOperations.NotificationSend);
}
