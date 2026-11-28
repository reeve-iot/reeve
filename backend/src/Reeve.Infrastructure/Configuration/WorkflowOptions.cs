using System.ComponentModel.DataAnnotations;
using Reeve.Domain.Entities;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Configuration;

public sealed class WorkflowOptions
{
    public const string SectionName = "Workflow";

    public WorkflowTraceMode TraceMode { get; init; } = WorkflowTraceMode.Errors;

    public const int DefaultMaxPayloadValueBytes = 1024;

    [Range(1, int.MaxValue, ErrorMessage = "MaxPayloadValueBytes must be greater than 0")]
    public int MaxPayloadValueBytes { get; init; } = DefaultMaxPayloadValueBytes;

    public WorkflowVersionRetentionOptions Retention { get; init; } = new();

    public WorkflowExecutionHistoryRetentionOptions ExecutionHistory { get; init; } = new();

    public WorkflowEngineOptions Engine { get; init; } = new();

    [Range(5, 3600)]
    public int WaitPollIntervalSeconds { get; init; } = 5;

    [Range(1, 86400)]
    public int JournalReconcileIntervalSeconds { get; init; } = 900;

    [Range(1, 1440)]
    public int JournalReconcileGraceMinutes { get; init; } = 15;

    [Range(1, 5000)]
    public int JournalReconcileMaxBatch { get; init; } = 200;
}

public sealed class WorkflowEngineOptions
{
    public int ResumeIntervalSeconds
    {
        get;
        init => field = value is >= 1 and <= 3600
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:ResumeIntervalSeconds must be between 1 and 3600.");
    } = 30;

    public string? ReplicaId { get; init; }

    public int ResumeMaxBatch
    {
        get;
        init => field = value is >= 1 and <= 1000
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:ResumeMaxBatch must be between 1 and 1000.");
    } = 50;

    public bool AuditTransitions { get; init; } = false;

    public int CancellationPollSeconds
    {
        get;
        init => field = value is >= 1 and <= 3600
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:CancellationPollSeconds must be between 1 and 3600.");
    } = 5;

    public int FireDedupWindowSeconds
    {
        get;
        init => field = value is >= 1 and <= 300
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:FireDedupWindowSeconds must be between 1 and 300.");
    } = 5;

    public bool RetryOnlyIdempotentBlocks { get; init; } = true;

    public int? ContainerTimeoutSeconds
    {
        get;
        init => field = value is null or (>= 1 and <= 86_400)
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value,
                "Workflow:Engine:ContainerTimeoutSeconds must be between 1 and 86400; leave it unset for none.");
    }

    public int? DurableSleepParkWhenAtLeastSeconds
    {
        get;
        init => field = value is null or (>= 1 and <= 86_400)
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value,
                "Workflow:Engine:DurableSleepParkWhenAtLeastSeconds must be between 1 and 86400; leave it empty "
                + "to keep every sleep in the process.");
    } = 30;

    public int RefusedReplayGiveUpAfterSeconds
    {
        get;
        init => field = value is >= 60 and <= 86_400
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:RefusedReplayGiveUpAfterSeconds must be between 60 and 86400.");
    } = 3600;
}

public sealed class WorkflowVersionRetentionOptions
{
    public int MaxVersionsPerWorkflow { get; init; } = 50;
    public int RetentionDays { get; init; } = 365;
}

public sealed class WorkflowExecutionHistoryRetentionOptions
{
    [Range(1, 3650)]
    public int RetentionDays { get; init; } = 90;

    [Range(50, 50_000)]
    public int DeleteBatchSize { get; init; } = 1_000;

    [Range(50, 5_000_000)]
    public int MaxDeletesPerSweep { get; init; } = 50_000;

    [Range(1, 168)]
    public int SweepIntervalHours { get; init; } = 6;

    public int MaxSweepSeconds
    {
        get;
        init => field = value is >= 1 and <= 3600
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value,
                "Workflow:ExecutionHistory:MaxSweepSeconds must be between 1 and 3600.");
    } = 60;
}
