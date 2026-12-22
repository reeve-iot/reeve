namespace Reeve.Infrastructure.Plugins.Runtime;

internal static class ActivationStart
{
    internal static async Task<ActivationCall> StartAtTargetAsync(
        IPluginInstanceManager instances, Guid instanceId, string target, CancellationToken cancellationToken) =>
        new(
            CallKind.Start,
            new FaultSubject.Instance(instanceId),
            instances.IsSupervised(instanceId)
                ? await instances.WhenSupervisedRunsAsync(instanceId, target, cancellationToken).ConfigureAwait(false)
                : await instances.StartInstanceWithResultAsync(instanceId, cancellationToken).ConfigureAwait(false));
}
