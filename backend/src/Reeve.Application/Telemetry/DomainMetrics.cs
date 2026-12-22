using System.Collections.Immutable;
using System.Diagnostics.Metrics;

namespace Reeve.Application.Telemetry;

public sealed class DomainMetrics : IDisposable
{
    public const string MeterName = "Reeve.Domain";

    private readonly Meter meter;
    private readonly Counter<long> workflowExecutions;
    private readonly Histogram<double> workflowExecutionDuration;
    private readonly Counter<long> workflowNodeErrors;
    private readonly Counter<long> deviceCommands;
    private readonly Counter<long> pluginErrors;
    private readonly UpDownCounter<long> activeWorkflows;
    private readonly Counter<long> authLogins;
    private readonly Counter<long> signalrMessagesSent;
    private readonly Counter<long> discoveryCandidatesTotal;
    private readonly Histogram<double> discoveryScanDuration;
    private readonly Counter<long> workflowSupersessions;
    private readonly Counter<long> workflowDebugSessions;
    private readonly Histogram<double> workflowDebugPauseDuration;
    private readonly Counter<long> workflowSuspensionsTotal;
    private readonly Histogram<double> workflowSuspensionDuration;
    private readonly Counter<long> workflowSuspensionWakes;
    private Func<IReadOnlyDictionary<string, int>?>? suspensionCountProvider;
    private readonly Histogram<int> workflowRecoveryClaimedRows;
    private readonly Histogram<long> workflowRunImageSize;
    private readonly Counter<long> workflowRecoveryEndings;
    private readonly Counter<long> clusterBusPublished;
    private readonly Counter<long> clusterBusReceived;
    private readonly Counter<long> matterBridgeButtonPresses;
    private readonly Counter<long> windowClaimErrors;
    private readonly Counter<long> triggerRunsDropped;
    private readonly Counter<long> triggerRunsUnordered;
    private readonly Counter<long> telemetryDedupStoreFailures;
    private readonly Histogram<int> deviceIngestBatchSize;
    private readonly Counter<long> deviceIngestQueueDropped;

    public DomainMetrics(IMeterFactory meterFactory)
    {
        meter = meterFactory.Create(MeterName);

        workflowExecutions = meter.CreateCounter<long>(
            "reeve_workflow_executions_total",
            description: "Total number of workflow executions.");

        workflowExecutionDuration = meter.CreateHistogram<double>(
            "reeve_workflow_execution_duration_seconds",
            unit: "s",
            description: "Duration of workflow executions in seconds.");

        workflowNodeErrors = meter.CreateCounter<long>(
            "reeve_workflow_node_errors_total",
            description: "Total number of workflow node execution errors.");

        deviceCommands = meter.CreateCounter<long>(
            "reeve_device_commands_total",
            description: "Total number of device commands dispatched.");

        pluginErrors = meter.CreateCounter<long>(
            "reeve_plugin_errors_total",
            description: "Total number of plugin errors.");

        activeWorkflows = meter.CreateUpDownCounter<long>(
            "reeve_active_workflows",
            description: "Number of currently executing workflows.");

        authLogins = meter.CreateCounter<long>(
            "reeve_auth_logins_total",
            description: "Total number of authentication login attempts.");

        signalrMessagesSent = meter.CreateCounter<long>(
            "reeve_signalr_messages_sent_total",
            description: "Total number of SignalR messages sent to clients. Labels: filtered (true|false).");

        discoveryCandidatesTotal = meter.CreateCounter<long>(
            "reeve_discovery_candidates_total",
            description: "Total number of new device candidates discovered.");

        discoveryScanDuration = meter.CreateHistogram<double>(
            "reeve_discovery_scan_duration_seconds",
            unit: "s",
            description: "Duration of a discovery scan per provider in seconds.",
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [0.01, 0.1, 0.5, 1.0, 5.0, 15.0]
            });

        workflowSupersessions = meter.CreateCounter<long>(
            "reeve_workflow_supersession_total",
            description: "Per-workflow concurrency-coordinator decisions. Labels: workflow_id, mode, outcome.");

        workflowDebugSessions = meter.CreateCounter<long>(
            "reeve_workflow_debug_sessions_total",
            description: "Total number of workflow debug sessions. Labels: outcome (completed|failed|cancelled|killed|abandoned).");

        workflowDebugPauseDuration = meter.CreateHistogram<double>(
            "reeve_workflow_debug_pause_duration_seconds",
            unit: "s",
            description: "Duration the workflow engine spent awaiting a debugger step/resume command from the UI.");

        workflowSuspensionsTotal = meter.CreateCounter<long>(
            "reeve_workflow_suspensions_total",
            description: "Total workflow suspensions. Labels: kind (trigger|template), outcome (satisfied|timed_out|cancelled).");
        workflowSuspensionDuration = meter.CreateHistogram<double>(
            "reeve_workflow_suspension_duration_seconds",
            unit: "s",
            description: "Duration of workflow suspensions from suspend to resume. Labels: kind.");
        meter.CreateObservableGauge(
            "reeve_workflow_active_suspensions",
            ObserveActiveSuspensions,
            description: "Suspension rows currently Suspended, read from the store once per scrape. Labels: kind (trigger|template|sleep).");

        workflowRecoveryClaimedRows = meter.CreateHistogram<int>(
            "reeve_workflow_recovery_claimed_rows",
            description: "Run rows each workflow recovery pass claimed, one measurement per pass, zero included.",
            advice: new InstrumentAdvice<int>
            {
                HistogramBucketBoundaries = [0, 1, 5, 10, 25, 50, 100, 250, 500, 1000]
            });

        workflowRunImageSize = meter.CreateHistogram<long>(
            "reeve_workflow_run_image_size_bytes",
            unit: "By",
            description: "Size of the run image each commit of a workflow run wrote.",
            advice: new InstrumentAdvice<long>
            {
                HistogramBucketBoundaries = [1_024, 4_096, 16_384, 65_536, 262_144, 1_048_576, 4_194_304, 16_777_216]
            });

        workflowRecoveryEndings = meter.CreateCounter<long>(
            "reeve_workflow_recovery_endings_total",
            description: "Claimed runs recovery ended without re-entering them. Labels: reason.");

        workflowSuspensionWakes = meter.CreateCounter<long>(
            "reeve_workflow_suspension_wakes_total",
            description: "Wakes published to the engine's waker, by what it did with each. Labels: outcome (taken|not_ready|not_mine|lost|held|dropped|failed); held is not terminal.");

        clusterBusPublished = meter.CreateCounter<long>(
            "reeve_cluster_bus_published_total",
            description: "Total cross-replica messages published on the cluster bus. Labels: channel.");

        windowClaimErrors = meter.CreateCounter<long>(
            "reeve_window_claim_errors_total",
            description: "Window claims admitted because Redis failed in a way the cluster library does not decide. Labels: use.");

        clusterBusReceived = meter.CreateCounter<long>(
            "reeve_cluster_bus_received_total",
            description: "Total cross-replica messages received (post own-origin skip) on the cluster bus. Labels: channel.");

        matterBridgeButtonPresses = meter.CreateCounter<long>(
            "reeve_matter_bridge_button_presses_total",
            description: "Matter bridge button presses by outcome. Labels: outcome (delivered|deduplicated|send_failed on the link holder; forwarded|no_receiver|dropped|stale|queue_full on a replica that forwards).");

        triggerRunsDropped = meter.CreateCounter<long>(
            "reeve_trigger_runs_dropped_total",
            description: "Trigger fires whose run never ran on this replica. Labels: reason (queue_full|notification_queue_full|shutting_down).");

        triggerRunsUnordered = meter.CreateCounter<long>(
            "reeve_trigger_runs_unordered_total",
            description: "Trigger runs that gave up waiting for the fire queued before them, of the same automation, and were admitted out of order.");

        telemetryDedupStoreFailures = meter.CreateCounter<long>(
            "reeve_telemetry_dedup_store_failures_total",
            description: "Cluster telemetry last-value store calls that failed; ingest stored the readings without cross-replica dedup. Labels: operation (read|claim|advance).");

        deviceIngestQueueDropped = meter.CreateCounter<long>("reeve_device_ingest_queue_dropped_total", description: "Device ingest items dropped. Labels: sink_kind, reason.");

        deviceIngestBatchSize = meter.CreateHistogram<int>(
            "reeve_device_ingest_batch_size",
            description: "State updates each device ingest batch carried, one measurement per batch. Labels: plugin_type.",
            advice: new InstrumentAdvice<int>
            {
                HistogramBucketBoundaries = [1, 2, 3, 5, 10, 20, 50]
            });
    }

    public void RecordWorkflowExecutionStarted()
    {
        activeWorkflows.Add(1);
    }

    public void RecordWorkflowExecutionCompleted(string status, double durationSeconds, string? triggerType = null)
    {
        RecordWorkflowExecutionStopped();
        RecordWorkflowExecutionEnded(status, durationSeconds, triggerType);
    }

    public void RecordWorkflowExecutionStopped() => activeWorkflows.Add(-1);

    public void RecordWorkflowExecutionEnded(string status, double durationSeconds, string? triggerType = null)
    {
        if (triggerType is not null)
        {
            var tags = new KeyValuePair<string, object?>[]
            {
                new("status", status),
                new("trigger_type", triggerType)
            };
            workflowExecutions.Add(1, tags);
            workflowExecutionDuration.Record(durationSeconds, tags);
        }
        else
        {
            workflowExecutions.Add(1, new KeyValuePair<string, object?>("status", status));
            workflowExecutionDuration.Record(durationSeconds, new KeyValuePair<string, object?>("status", status));
        }
    }

    public void RecordWorkflowNodeError(string blockType, string policy, bool caught, string exceptionType)
    {
        workflowNodeErrors.Add(1,
            new KeyValuePair<string, object?>("block_type", blockType),
            new KeyValuePair<string, object?>("policy", policy),
            new KeyValuePair<string, object?>("caught", caught),
            new KeyValuePair<string, object?>("exception_type", exceptionType));
    }

    public void RecordWorkflowRunImageSize(long bytes) => workflowRunImageSize.Record(bytes);

    public void RecordDeviceCommand(string plugin, string result)
    {
        deviceCommands.Add(1,
            new KeyValuePair<string, object?>("plugin", plugin),
            new KeyValuePair<string, object?>("result", result));
    }

    public void RecordPluginError(string plugin, string? errorType = null)
    {
        if (errorType is not null)
        {
            pluginErrors.Add(1,
                new KeyValuePair<string, object?>("plugin", plugin),
                new KeyValuePair<string, object?>("error_type", errorType));
        }
        else
        {
            pluginErrors.Add(1, new KeyValuePair<string, object?>("plugin", plugin));
        }
    }

    public void RecordAuthLogin(string result)
    {
        authLogins.Add(1, new KeyValuePair<string, object?>("result", result));
    }

    public void RecordSignalRMessageSent()
    {
        signalrMessagesSent.Add(1);
    }

    public void RecordSignalRMessageSent(bool filtered) => RecordSignalRMessagesSent(1, filtered);

    public void RecordSignalRMessagesSent(int count, bool filtered)
    {
        signalrMessagesSent.Add(count, new KeyValuePair<string, object?>("filtered", filtered));
    }

    public void RecordDiscoveryCandidate(string type)
    {
        discoveryCandidatesTotal.Add(1, new KeyValuePair<string, object?>("type", type));
    }

    public void RecordDiscoveryScanDuration(string provider, double durationSeconds)
    {
        discoveryScanDuration.Record(durationSeconds, new KeyValuePair<string, object?>("provider", provider));
    }

    public void RecordTriggerRunDropped(string reason)
    {
        triggerRunsDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    public void RecordTriggerRunUnordered()
    {
        triggerRunsUnordered.Add(1);
    }

    public static class TriggerRunDropReason
    {
        public const string QueueFull = "queue_full";
        public const string NotificationQueueFull = "notification_queue_full";
        public const string ShuttingDown = "shutting_down";
    }

    public void RecordWorkflowSupersession(Guid workflowId, string mode, string outcome)
    {
        workflowSupersessions.Add(1,
            new KeyValuePair<string, object?>("workflow_id", workflowId.ToString()),
            new KeyValuePair<string, object?>("mode", mode),
            new KeyValuePair<string, object?>("outcome", outcome));
    }

    public void RecordWorkflowDebugSession(string outcome)
    {
        workflowDebugSessions.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }

    public void RecordWorkflowDebugPauseDuration(double durationSeconds)
    {
        workflowDebugPauseDuration.Record(durationSeconds);
    }

    public static class WorkflowDebugSessionOutcomeLabel
    {
        public const string Completed = "completed";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
        public const string Killed = "killed";
        public const string Abandoned = "abandoned";
    }

    public void SetSuspensionCountProvider(Func<IReadOnlyDictionary<string, int>?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Volatile.Write(ref suspensionCountProvider, provider);
    }

    public void RecordSuspensionResolved(string kind, string outcome, double durationSeconds)
    {
        workflowSuspensionsTotal.Add(1,
            new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("outcome", outcome));
        workflowSuspensionDuration.Record(durationSeconds,
            new KeyValuePair<string, object?>("kind", kind));
    }

    public void RecordSuspensionWake(string outcome)
    {
        workflowSuspensionWakes.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }

    private IEnumerable<Measurement<int>> ObserveActiveSuspensions()
    {
        if (Volatile.Read(ref suspensionCountProvider)?.Invoke() is not { } counts) yield break;

        foreach (var kind in SuspensionKindLabel.All)
        {
            var count = counts.TryGetValue(kind, out var value) ? value : 0;
            yield return new Measurement<int>(count, new KeyValuePair<string, object?>("kind", kind));
        }
    }

    public static class SuspensionKindLabel
    {
        public const string Trigger = "trigger";
        public const string Template = "template";
        public const string Sleep = "sleep";

        public const string SubWorkflow = "sub_workflow";
        public const string Property = "property";

        public static readonly ImmutableArray<string> All = [Trigger, Template, Sleep, SubWorkflow, Property];

        public static string? Of(ReeveWorkflow.Core.Model.WorkflowSuspensionKind kind) => kind switch
        {
            ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger => Trigger,
            ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitTemplate => Template,
            ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Sleep => Sleep,
            ReeveWorkflow.Core.Model.WorkflowSuspensionKind.SubWorkflow => SubWorkflow,
            ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Predicate => Property,
            _ => null,
        };
    }

    public static class SuspensionOutcomeLabel
    {
        public const string TimedOut = "timed_out";
        public const string Cancelled = "cancelled";
        public const string Succeeded = "succeeded";
        public const string Failed = "failed";
    }

    public void RecordWorkflowRecoveryClaim(int rows) => workflowRecoveryClaimedRows.Record(rows);

    public void RecordWorkflowRecoveryEnding(string reason) =>
        workflowRecoveryEndings.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public static class RecoveryEndingReasonLabel
    {
        public const string DispatchedByAnotherRun = "dispatched_by_another_run";
        public const string NotIdempotent = "block_not_idempotent_during_recovery";
        public const string RefusedAtReentry = "block_not_idempotent_at_reentry";
        public const string Replayed = "replayed_by_recovery";
        public const string ResumeFailed = "resume_failed";
        public const string NotAdmitted = "not_admitted";
        public const string ResumeValueInvalid = "resume_value_invalid";
    }

    public static class SuspensionWakeOutcomeLabel
    {
        public const string Taken = "taken";
        public const string NotReady = "not_ready";
        public const string NotMine = "not_mine";
        public const string Lost = "lost";
        public const string Held = "held";
        public const string Dropped = "dropped";
        public const string Failed = "failed";

        public static readonly ImmutableArray<string> All = [Taken, NotReady, NotMine, Lost, Held, Dropped, Failed];
    }

    public void RecordClusterBusPublished(string channel) =>
        clusterBusPublished.Add(1, new KeyValuePair<string, object?>("channel", channel));

    public void RecordMatterBridgeButtonPress(string outcome) =>
        matterBridgeButtonPresses.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void RecordWindowClaimError(string use) =>
        windowClaimErrors.Add(1, new KeyValuePair<string, object?>("use", use));

    public void RecordClusterBusReceived(string channel) =>
        clusterBusReceived.Add(1, new KeyValuePair<string, object?>("channel", channel));

    public void RecordTelemetryDedupStoreFailure(string operation) =>
        telemetryDedupStoreFailures.Add(1, new KeyValuePair<string, object?>("operation", operation));

    public void RecordDeviceIngestBatch(string pluginType, int updates) =>
        deviceIngestBatchSize.Record(updates, new KeyValuePair<string, object?>("plugin_type", pluginType));

    public void RecordDeviceIngestQueueDropped(string sinkKind, string reason) =>
        deviceIngestQueueDropped.Add(1, new KeyValuePair<string, object?>("sink_kind", sinkKind), new KeyValuePair<string, object?>("reason", reason));

    public void Dispose() => meter.Dispose();
}
