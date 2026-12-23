using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Automations.Marks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Fires;

internal sealed partial class AutomationFires(
    ITriggerMarks marks,
    AutomationTriggerMatchGate matchGate,
    ReeveWorkflowWakeSource wakeSource,
    IAutomationRunStarts runStarts,
    DroppedPayloadKeyNotes notes,
    DomainMetrics metrics,
    IOptions<WorkflowOptions> workflowOptions,
    IHostApplicationLifetime lifetime,
    ILogger<AutomationFires> logger) : IAutomationFires, IHostedService, IDisposable
{
    internal const int QueueCount = 8;
    internal const int QueueCapacity = 1_000;

    private static readonly ActivitySource Source = new(WorkflowTelemetryNames.ActivitySource);

    private readonly int _maxPayloadValueBytes = workflowOptions.Value.MaxPayloadValueBytes;

    [SingleNodeState("The fires this replica learned about and has not started yet. They are lost with the process.")]
    private readonly Channel<QueuedFire>[] _queues =
        [.. Enumerable.Range(0, QueueCount).Select(_ => Channel.CreateBounded<QueuedFire>(new BoundedChannelOptions(QueueCapacity) { SingleReader = true }))];

    [SingleNodeState("Which blocked devices this replica has logged; a peer or a restarted process logs each once more.")]
    private readonly ConcurrentDictionary<(Guid AutomationId, Guid DeviceId), byte> _hiddenFiringDevices = new();

    private readonly CancellationTokenSource _abandoned = new();
    private Task[] _readers = [];
    private volatile bool _closed;
    private int _waiting;
    private long _dropped;

    public void Enqueue(AutomationFire fire)
    {
        Interlocked.Increment(ref _waiting);
        if (_queues[QueueOf(fire.AutomationId)].Writer.TryWrite(new QueuedFire(fire, Activity.Current?.Context ?? default)))
        {
            return;
        }

        Interlocked.Decrement(ref _waiting);
        Drop(fire);
    }

    public async Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken)
    {
        if (fire.Interval is { } interval
            && !await marks.TryTakeIntervalAsync(fire.TriggerId, interval.Subject, interval.Length, cancellationToken))
        {
            return AutomationFireResult.NotStarted;
        }

        var automation = await matchGate.LoadAsync(fire.AutomationId, cancellationToken);
        if (fire.FiringDeviceId is { } deviceId && automation is not null
            && !await OwnerSeesFiringDeviceAsync(fire, automation.WorkflowId, deviceId))
        {
            return AutomationFireResult.NotStarted;
        }

        var payload = TriggerPayloadBounds.Apply(fire.Payload, out var droppedKeys, out var droppedCount);
        var dropped = droppedCount > 0 ? TriggerPayloadBounds.Describe(droppedKeys, droppedCount) : null;
        if (dropped is not null)
        {
            logger.LogWarning("Trigger {TriggerId} ({TriggerTypeId}) of automation {AutomationId} fired with {DroppedCount} payload key(s) outside the bound ({DroppedKeys}).",
                fire.TriggerId, fire.TriggerTypeId, fire.AutomationId, droppedCount, dropped);
        }

        await WakeWaitingRunsAsync(fire, payload, dropped, cancellationToken);

        if (await matchGate.AdmitRunAsync(fire, automation, cancellationToken) is not { } run)
        {
            return AutomationFireResult.NotStarted;
        }

        var decision = await runStarts.StartAsync(
            new AutomationRunStart(
                run.WorkflowId, fire.AutomationId, fire.TriggerId, fire.OccurredAtUtc, payload, run.InputParametersJson, run.IsDebugMode, dropped),
            cancellationToken);
        return decision.Kind switch
        {
            WorkflowAdmissionDecisionKind.Admitted => AutomationFireResult.Started,
            WorkflowAdmissionDecisionKind.Queued => AutomationFireResult.Queued,
            _ => AutomationFireResult.NotStarted,
        };
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _readers = [.. _queues.Select(queue => Task.Run(() => ReadAsync(queue.Reader, _abandoned.Token), CancellationToken.None))];
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _closed = true;
        foreach (var queue in _queues)
        {
            queue.Writer.TryComplete();
        }

        try
        {
            await Task.WhenAll(_readers).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _abandoned.CancelAsync();
        }

        var left = Volatile.Read(ref _waiting);
        for (var fire = 0; fire < left; fire++)
        {
            metrics.RecordTriggerRunDropped(DomainMetrics.TriggerRunDropReason.ShuttingDown);
        }

        if (left > 0)
        {
            logger.LogWarning("This replica stopped before {Count} fired trigger(s) started their automation.", left);
        }
    }

    public void Dispose() => _abandoned.Dispose();

    internal static int QueueOf(Guid automationId) => (int)((uint)automationId.GetHashCode() % QueueCount);

    private async Task ReadAsync(ChannelReader<QueuedFire> queue, CancellationToken abandoned)
    {
        await foreach (var (fire, origin) in queue.ReadAllAsync(abandoned))
        {
            using var activity = Source.StartActivity("trigger.fire", ActivityKind.Internal, origin);
            try
            {
                await FireAsync(fire, abandoned);
            }
            catch (Exception) when (lifetime.ApplicationStopping.IsCancellationRequested || abandoned.IsCancellationRequested)
            {
                continue;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Automation {AutomationId} did not run for trigger {TriggerId}: its start failed.",
                    fire.AutomationId, fire.TriggerId);
            }

            Interlocked.Decrement(ref _waiting);
        }
    }

    private void Drop(AutomationFire fire)
    {
        metrics.RecordTriggerRunDropped(
            _closed ? DomainMetrics.TriggerRunDropReason.ShuttingDown : DomainMetrics.TriggerRunDropReason.QueueFull);
        var total = Interlocked.Increment(ref _dropped);
        if (total % 100 != 1)
        {
            return;
        }

        logger.LogWarning(
            "Automation {AutomationId} did not run for trigger {TriggerId}: {Reason} ({Total} dropped so far).",
            fire.AutomationId, fire.TriggerId,
            _closed ? "this replica is stopping" : "too many fired triggers wait for their start; check the database and for sleeping automations",
            total);
    }

    private async Task<bool> OwnerSeesFiringDeviceAsync(AutomationFire fire, Guid workflowId, Guid deviceId)
    {
        var hidden = (fire.AutomationId, deviceId);
        var answer = await matchGate.OwnerMayViewFiringDeviceAsync(workflowId, deviceId);
        if (answer == OwnerDeviceAnswer.MayView)
        {
            _hiddenFiringDevices.TryRemove(hidden, out _);
            return true;
        }

        if (answer == OwnerDeviceAnswer.MayNotView && _hiddenFiringDevices.TryAdd(hidden, 0))
        {
            LogHiddenDeviceBlocksFire(logger, fire.AutomationId, deviceId, fire.TriggerId);
        }

        return false;
    }

    private async Task WakeWaitingRunsAsync(
        AutomationFire fire, IReadOnlyDictionary<string, object?>? payload, string? dropped, CancellationToken cancellationToken)
    {
        try
        {
            var woken = await wakeSource.WakeAndNameRunsWaitingForAsync(
                fire.TriggerId.ToString(),
                () => WakeData(fire, payload),
                token => matchGate.AllowsWakeAsync(
                    fire.TriggerId, new ArmedTriggerIdentity(fire.TriggerTypeId, fire.ConfigurationJson), token),
                cancellationToken);

            if (dropped is not null)
            {
                foreach (var run in woken.Distinct())
                {
                    await notes.NoteInWokenRunAsync(run, fire.TriggerId, dropped, cancellationToken);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ReeveWorkflowWakeSource.SayTheWakeFailed(logger, ex, fire.TriggerId);
        }
    }

    private Dictionary<string, object?> WakeData(AutomationFire fire, IReadOnlyDictionary<string, object?>? payload)
    {
        var envelope = payload is null ? [] : WorkflowPayloadSanitizer.Sanitize(payload, _maxPayloadValueBytes);
        envelope[TriggerEnvelope.TriggerIdKey] = fire.TriggerId.ToString();
        envelope[TriggerEnvelope.IdKey] = fire.TriggerId.ToString();
        envelope[TriggerEnvelope.FiredAtKey] = fire.OccurredAtUtc.ToString("O");
        return new Dictionary<string, object?>(StringComparer.Ordinal) { ["triggerData"] = envelope };
    }

    private sealed record QueuedFire(AutomationFire Fire, ActivityContext Origin);

    [LoggerMessage(Level = LogLevel.Information, Message = "Automation {AutomationId} did not run: its workflow's owner may not view device {DeviceId}, so trigger {TriggerId} on it does not fire. Logged once until the owner can view the device again.")]
    private static partial void LogHiddenDeviceBlocksFire(ILogger logger, Guid automationId, Guid deviceId, Guid triggerId);
}
