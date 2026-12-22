using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed class RedescribeJobHandler(
    IDeviceModelRedescribeSourceResolver sources,
    IPluginInstanceManager plugins,
    IDeviceModelJobStore jobs,
    IPooledInstanceHosts hosts,
    IOptions<DeviceModelOptions> modelOptions,
    ILogger<RedescribeJobHandler> logger) : IDeviceModelRedescribeHandler
{
    private const string PluginNotRunning = "plugin-not-running";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task HandleAsync(DeviceModelJob job, CancellationToken cancellationToken)
    {
        var result = await RunAsync(job, cancellationToken).ConfigureAwait(false);
        switch (result.Kind)
        {
            case RunKind.Failed:
                await FailAsync(job, result.Reason!, cancellationToken).ConfigureAwait(false);
                break;
            case RunKind.Retry:
                await ScheduleRetryAsync(job, result.Reason!, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task<RunResult> RunAsync(DeviceModelJob job, CancellationToken cancellationToken)
    {
        if (job.SourceId is not { } sourceId) return RunResult.Failed(PluginNotRunning);
        var source = await sources.ResolveAsync(sourceId, cancellationToken).ConfigureAwait(false);
        if (source is null) return RunResult.Failed(PluginNotRunning);
        if (plugins.GetInputPlugin(source.PluginInstanceId) is not { } plugin) return RunResult.Failed(PluginNotRunning);
        RedescribeOptions options;
        try { options = JsonSerializer.Deserialize<RedescribeOptions>(job.Options, JsonOptions) ?? new RedescribeOptions(); }
        catch (JsonException) { return RunResult.Failed("invalid-options"); }

        RedescribeResult result;
        using (var timeout = new CancellationTokenSource(modelOptions.Value.RedescribeCallTimeout))
        using (var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        {
            try
            {
                result = await plugin.RedescribeDeviceAsync(source.ExternalId, options, call.Token).AsTask()
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return RunResult.Failed("timeout");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (PooledCallFailures.MetNoPoolOrLostIt(ex))
            {
                logger.LogInformation("The pool of the plugin of source {SourceId} is not connected; the redescribe job is tried again.", sourceId);
                return RunResult.Retry(PluginNotRunning);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Plugin redescribe call failed for source {SourceId}.", sourceId);
                return RunResult.Failed("plugin-error");
            }
        }

        switch (result)
        {
            case RedescribeResult.NotSupported:
                return RunResult.Failed("not-supported");
            case RedescribeResult.Unreachable or RedescribeResult.NotOwner:
                return RunResult.Failed("unreachable");
            case RedescribeResult.Described described:
                return await ApplyDescribedAsync(job, source, described, cancellationToken).ConfigureAwait(false);
            default:
                return RunResult.Failed("unknown-result");
        }
    }

    private async Task<RunResult> ApplyDescribedAsync(DeviceModelJob job, DeviceModelRedescribeSource jobSource,
        RedescribeResult.Described described, CancellationToken cancellationToken)
    {
        LogUnclaimedReplacements(jobSource, described);
        var summaryIds = described.Devices.Count == 1 ? described.ReplacesSourceIds : null;
        LogIgnoredReplacedSources(jobSource, described);
        if (await SinkOfAsync(jobSource.PluginInstanceId, cancellationToken).ConfigureAwait(false) is not { } sink)
            return RunResult.Failed(PluginNotRunning);
        var (ownResult, ownReported, ownApplyFailed) = await ApplyDevicesAsync(job, jobSource, described, sink, summaryIds, cancellationToken).ConfigureAwait(false);
        if (!ownReported) return RunResult.Failed("invalid-descriptor");
        var read = await jobs.ReadWithRevalidationAsync(job.Id, cancellationToken).ConfigureAwait(false);
        if (read?.Job.State is DeviceModelJobStates.Applied or DeviceModelJobStates.Unchanged)
            return RunResult.Completed;
        if (ownResult is null) return RunResult.Failed(ownApplyFailed ? "apply-failed" : "registration-failed");
        return RunResult.Completed;
    }

    private async Task<IRedescribeDeviceEventSink?> SinkOfAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            var host = await hosts.GetAsync(instanceId, null, cancellationToken).ConfigureAwait(false);
            return host.DeviceEvents as IRedescribeDeviceEventSink;
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            return null;
        }
    }

    private void LogUnclaimedReplacements(DeviceModelRedescribeSource jobSource, RedescribeResult.Described described)
    {
        var unclaimed = (described.Replacements ?? []).Where(item => described.Devices.All(device => device.SourceId != item.NewSourceId)).ToList();
        if (unclaimed.Count > 0)
            logger.LogWarning("Redescribe result for source {SourceId} has {Count} replacements for a source it does not describe; they are ignored.",
                jobSource.ExternalId, unclaimed.Count);
    }

    private void LogIgnoredReplacedSources(DeviceModelRedescribeSource jobSource, RedescribeResult.Described described)
    {
        if (described.Devices.Count != 1 && described.ReplacesSourceIds is { Count: > 0 } && (described.Replacements?.Count ?? 0) == 0)
            logger.LogWarning("Redescribe result for source {SourceId} lists replaced sources but describes {Count} devices; the list is ignored.",
                jobSource.ExternalId, described.Devices.Count);
    }

    private async Task<(DeviceModelGateResult? OwnResult, bool OwnReported, bool OwnApplyFailed)> ApplyDevicesAsync(
        DeviceModelJob job, DeviceModelRedescribeSource jobSource, RedescribeResult.Described described,
        IRedescribeDeviceEventSink sink, IReadOnlyList<string>? summaryIds, CancellationToken cancellationToken)
    {
        DeviceModelGateResult? ownResult = null;
        var ownReported = false;
        var ownApplyFailed = false;
        foreach (var reported in described.Devices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var device = WithReplacements(reported, described.Replacements);
            var isOwnSource = string.Equals(device.SourceId, jobSource.ExternalId, StringComparison.Ordinal);
            if (isOwnSource) ownReported = true;
            var outcome = await ApplyOneAsync(sink, device, isOwnSource, job.Id, summaryIds, cancellationToken).ConfigureAwait(false);
            if (isOwnSource && outcome.Failed) ownApplyFailed = true;
            else if (isOwnSource) ownResult = outcome.Result;
        }
        return (ownResult, ownReported, ownApplyFailed);
    }

    private async Task<(bool Failed, DeviceModelGateResult? Result)> ApplyOneAsync(IRedescribeDeviceEventSink sink, TypedDiscoveredDevice device,
        bool isOwnSource, Guid jobId, IReadOnlyList<string>? summaryIds, CancellationToken cancellationToken)
    {
        try
        {
            if (isOwnSource)
            {
                var ownResult = await sink.DeviceRedescribedAsync(device, jobId, cancellationToken, summaryIds is { Count: > 0 } ? summaryIds : null)
                    .ConfigureAwait(false);
                if (ownResult is null) logger.LogWarning("Redescribe discovery could not register source {SourceId}.", device.SourceId);
                return (false, ownResult);
            }
            await sink.DeviceRedescribedAsync(device, null, cancellationToken, summaryIds is { Count: > 0 } ? summaryIds : null).ConfigureAwait(false);
            return (false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not apply redescribe result for source {SourceId}; continuing with siblings.", device.SourceId);
            return (true, null);
        }
    }

    internal static TypedDiscoveredDevice WithReplacements(TypedDiscoveredDevice device, IReadOnlyList<SourceChannelReplacement>? onResult)
    {
        var own = (onResult ?? []).Where(item => item.NewSourceId == device.SourceId).ToList();
        if (own.Count == 0) return device;
        var merged = (device.Replacements ?? []).Concat(own).Distinct().ToList();
        return device with { Replacements = merged };
    }

    private async Task ScheduleRetryAsync(DeviceModelJob job, string reason, CancellationToken cancellationToken)
    {
        if (job.ClaimedBy is null) return;
        await jobs.SetRedescribeRetryReasonAsync(job.Id, job.ClaimedBy, reason, cancellationToken).ConfigureAwait(false);
        var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Max(1, 5 * Math.Pow(2, Math.Min(job.Attempts, 3)))));
        await jobs.ScheduleRetryAsync(job.Id, job.ClaimedBy, delay, cancellationToken).ConfigureAwait(false);
    }

    private async Task FailAsync(DeviceModelJob job, string reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await jobs.TryCompleteAsync(job.Id, job.ClaimedBy ?? string.Empty, DeviceModelJobStates.Failed,
            reason, null, cancellationToken).ConfigureAwait(false);
    }

    private enum RunKind { Completed, Failed, Retry }

    private sealed record RunResult(RunKind Kind, string? Reason = null)
    {
        public static RunResult Completed { get; } = new(RunKind.Completed);
        public static RunResult Failed(string reason) => new(RunKind.Failed, reason);
        public static RunResult Retry(string reason) => new(RunKind.Retry, reason);
    }
}
