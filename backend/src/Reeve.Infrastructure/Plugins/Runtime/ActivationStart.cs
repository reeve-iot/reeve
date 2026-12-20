using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Runtime;

internal readonly record struct ActivationStartAnswer(ActivationCall Call, bool ReloadedOntoTarget);

internal static partial class ActivationStart
{
    internal static readonly Func<CancellationToken, Task<bool>> TargetOwnedByCaller = _ => Task.FromResult(true);

    internal static async Task<ActivationStartAnswer> StartAtTargetAsync(
        IPluginInstanceManager instances,
        Guid instanceId,
        string pluginTypeId,
        string? target,
        Func<CancellationToken, Task<bool>> targetStillInstalled,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var subject = new FaultSubject.Instance(instanceId);
        if (instances.IsSupervised(instanceId))
        {
            if (target is not null)
            {
                var awaited = await instances.WhenSupervisedRunsAsync(instanceId, target, cancellationToken).ConfigureAwait(false);
                return new ActivationStartAnswer(new ActivationCall(CallKind.Start, subject, awaited), false);
            }

            return new ActivationStartAnswer(new ActivationCall(CallKind.Start, subject, new CallResult.NotApplicable()), false);
        }

        var started = await instances.StartInstanceWithResultAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!AnsweredByAnotherBuild(started, target, out var answeredAt))
            return new ActivationStartAnswer(new ActivationCall(CallKind.Start, subject, started), false);

        if (!await targetStillInstalled(cancellationToken).ConfigureAwait(false))
        {
            LogActivationTargetNoLongerInstalled(logger, instanceId, pluginTypeId, answeredAt, target);
            return new ActivationStartAnswer(new ActivationCall(CallKind.Start, subject, started), false);
        }

        LogActivationReloadOntoTarget(logger, instanceId, pluginTypeId, answeredAt, target);
        var reloaded = await instances.ReloadPluginInstanceWithResultAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return new ActivationStartAnswer(new ActivationCall(CallKind.Start, subject, reloaded), true);
    }

    private static bool AnsweredByAnotherBuild(CallResult started, string? target, out string answeredAt)
    {
        answeredAt = started is CallResult.Ok { Version: { } version } ? version : string.Empty;
        return target is not null
            && answeredAt.Length > 0
            && !string.Equals(answeredAt, target, StringComparison.Ordinal);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin activation: plugin instance {InstanceId} of '{PluginTypeId}' runs {RunningVersion}, but the installation record no longer names {TargetVersion}; it is left for the activation of the recorded version.")]
    private static partial void LogActivationTargetNoLongerInstalled(ILogger logger, Guid instanceId, string pluginTypeId, string runningVersion, string? targetVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin activation: the start of plugin instance {InstanceId} of '{PluginTypeId}' was answered by a copy at {RunningVersion} that an earlier operation loaded; reloading it once so it loads {TargetVersion}.")]
    private static partial void LogActivationReloadOntoTarget(ILogger logger, Guid instanceId, string pluginTypeId, string runningVersion, string? targetVersion);
}
