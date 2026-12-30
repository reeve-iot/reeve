using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Configuration;

public sealed class WorkflowOptions
{
    public const string SectionName = "Workflow";

    public WorkflowTraceMode TraceMode { get; set; } = WorkflowTraceMode.Errors;

    public const int DefaultMaxPayloadValueBytes = 1024;

    public int MaxPayloadValueBytes
    {
        get;
        set => field = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Workflow:MaxPayloadValueBytes must be 1 or more.");
    } = DefaultMaxPayloadValueBytes;

    public WorkflowVersionRetentionOptions Retention { get; set; } = new();

    [ValidateObjectMembers(typeof(WorkflowExecutionHistoryRetentionOptionsAnnotationsValidator))]
    public WorkflowExecutionHistoryRetentionOptions ExecutionHistory { get; set; } = new();

    public WorkflowEngineOptions Engine { get; set; } = new();

    [Range(5, 3600)]
    public int WaitPollIntervalSeconds { get; set; } = 5;
}

public sealed class WorkflowEngineOptions
{
    public string? ReplicaId { get; set; }

    public bool RetryOnlyIdempotentBlocks { get; set; } = true;

    public int? ContainerTimeoutSeconds
    {
        get;
        set => field = value is null or (>= 1 and <= 86_400)
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value,
                "Workflow:Engine:ContainerTimeoutSeconds must be between 1 and 86400; leave it unset for none.");
    }

    public int RefusedReplayGiveUpAfterSeconds
    {
        get;
        set => field = value is >= 60 and <= 86_400
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:RefusedReplayGiveUpAfterSeconds must be between 60 and 86400.");
    } = 3600;

    public int RunImageWarningBytes
    {
        get;
        set => field = value is >= 65_536 and <= 1_073_741_824
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value, "Workflow:Engine:RunImageWarningBytes must be between 65536 and 1073741824.");
    } = 1_048_576;
}

public sealed class WorkflowVersionRetentionOptions
{
    public int MaxVersionsPerWorkflow { get; set; } = 50;
    public int RetentionDays { get; set; } = 365;
}

public sealed class WorkflowExecutionHistoryRetentionOptions
{
    [Range(1, 3650)]
    public int RetentionDays { get; set; } = 90;

    [Range(1, 3650)]
    public int ValueRetentionDays { get; set; } = 1;

    [Range(50, 50_000)]
    public int DeleteBatchSize { get; set; } = 1_000;

    [Range(50, 5_000_000)]
    public int MaxDeletesPerSweep { get; set; } = 50_000;

    [Range(1, 168)]
    public int SweepIntervalHours { get; set; } = 6;

    public int MaxSweepSeconds
    {
        get;
        set => field = value is >= 1 and <= 3600
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(value), value,
                "Workflow:ExecutionHistory:MaxSweepSeconds must be between 1 and 3600.");
    } = 60;
}

[OptionsValidator]
public sealed partial class WorkflowOptionsAnnotationsValidator : IValidateOptions<WorkflowOptions>;

[OptionsValidator]
public sealed partial class WorkflowExecutionHistoryRetentionOptionsAnnotationsValidator : IValidateOptions<WorkflowExecutionHistoryRetentionOptions>;
