using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public enum ObservationReaderMode
{
    Polling,
    Interrupt,
    Adaptive,
}

public sealed class WorkloadObservationReplicationOptions
{
    public const string SectionName = "Workloads:ObservationReplication";
    public const long KiB = 1024;
    public const long MiB = 1024 * KiB;
    public const long GiB = 1024 * MiB;
    public const long TiB = 1024 * GiB;

    public bool? Enabled { get; set; }

    [Range(KiB, 16 * GiB)]
    public long PerStreamBudgetBytes { get; set; } = 8 * MiB;

    [Range(KiB, 16 * GiB)]
    public long? TotalBudgetBytes { get; set; }

    [Range(1, 100)]
    public int TotalBudgetPercentOfMaxmemory { get; set; } = 20;

    [Range(KiB, 16 * GiB)]
    public long MaxEntryBytes { get; set; } = 256 * KiB;

    [Range(KiB, 16 * GiB)]
    public long MaxSnapshotBytes { get; set; } = MiB;

    [Range(KiB, 16 * GiB)]
    public long MaxBatchBytes { get; set; } = MiB;

    [Range(KiB, 16 * GiB)]
    public long WriterQueueBytes { get; set; } = 16 * MiB;

    [Range(KiB, 16 * GiB)]
    public long WriterQueueProcessBytes { get; set; } = 64 * MiB;

    [Range(KiB, 16 * GiB)]
    public long HandoverBufferBytes { get; set; } = 16 * MiB;

    [Range(KiB, 16 * GiB)]
    public long HandoverBufferProcessBytes { get; set; } = 64 * MiB;

    [Range(1, 300_000)]
    public int HandoverGraceMilliseconds { get; set; } = 5000;

    [Range(1, 600)]
    public int? HandoverDrainTimeoutSeconds { get; set; }

    [Range(KiB, 16 * GiB)]
    public long ReaderQueueBytes { get; set; } = 8 * MiB;

    [Range(KiB, 16 * GiB)]
    public long ReaderQueueProcessBytes { get; set; } = 64 * MiB;

    [Range(KiB, 16 * GiB)]
    public long ReaderMaxReplyBytes { get; set; } = MiB;

    [Range(50, 10_000)]
    public int PollIntervalMilliseconds { get; set; } = 250;

    public ObservationReaderMode? ReaderMode { get; set; }

    public ObservationReaderMode EffectiveReaderMode => ReaderMode ?? (PollIntervalMilliseconds > IdlePollIntervalMilliseconds
        ? ObservationReaderMode.Polling
        : ObservationReaderMode.Adaptive);

    [Range(250, 30_000)]
    public int IdlePollIntervalMilliseconds { get; set; } = 5000;

    [Range(0, TiB)]
    public long? RedisMaxmemoryBytes { get; set; }

    [Range(KiB, 16 * GiB)]
    public long MinShareBytes { get; set; } = MiB;

    [Range(1, 24 * 365)]
    public int DormantAfterHours { get; set; } = 24;

    [Range(5, 3600)]
    public int CheckpointIntervalSeconds { get; set; } = 60;

    [Range(1, 1000)]
    public int BatchIntervalMilliseconds { get; set; } = 20;

    [Range(1, 10_000)]
    public int MaxBatchEntries { get; set; } = 256;

    [Range(10, 60_000)]
    public int HeartbeatIntervalMilliseconds { get; set; } = 1000;

    [Range(10, 60_000)]
    public int OpenRetryMilliseconds { get; set; } = 200;

    [Range(0, 60_000)]
    public int CloseFlushMilliseconds { get; set; } = 1000;

    [Range(1, 3600)]
    public int OomRetryMinSeconds { get; set; } = 5;

    [Range(1, 3600)]
    public int OomRetryMaxSeconds { get; set; } = 60;

    [Range(1, 3600)]
    public int InstanceRegistrationSeconds { get; set; } = 60;

    [Range(1, 3600)]
    public int InstanceCountCacheSeconds { get; set; } = 10;

    [Range(100, 30_000)]
    public int InstanceCountRefreshTimeoutMilliseconds { get; set; } = 2000;

    public TimeSpan HandoverGrace => TimeSpan.FromMilliseconds(HandoverGraceMilliseconds);
    public TimeSpan HandoverDrainTimeout => HandoverDrainTimeoutSeconds is { } seconds
        ? TimeSpan.FromSeconds(seconds)
        : HandoverGrace + TimeSpan.FromSeconds(5);
    public TimeSpan PollInterval => TimeSpan.FromMilliseconds(PollIntervalMilliseconds);
    public TimeSpan IdlePollInterval => TimeSpan.FromMilliseconds(IdlePollIntervalMilliseconds);

    public TimeSpan NotReplicatingAfter => HandoverGrace + TimeSpan.FromSeconds(5);
    public TimeSpan DormantAfter => TimeSpan.FromHours(DormantAfterHours);
    public TimeSpan CheckpointInterval => TimeSpan.FromSeconds(CheckpointIntervalSeconds);
}

public sealed class WorkloadObservationReplicationOptionsValidator : IValidateOptions<WorkloadObservationReplicationOptions>
{
    public ValidateOptionsResult Validate(string? name, WorkloadObservationReplicationOptions options)
    {
        var failures = new List<string>();
        if (options.WriterQueueBytes > options.WriterQueueProcessBytes)
            failures.Add("WriterQueueBytes must not exceed WriterQueueProcessBytes.");
        if (options.HandoverBufferBytes > options.HandoverBufferProcessBytes)
            failures.Add("HandoverBufferBytes must not exceed HandoverBufferProcessBytes.");
        if (options.ReaderQueueBytes > options.ReaderQueueProcessBytes)
            failures.Add("ReaderQueueBytes must not exceed ReaderQueueProcessBytes.");
        if (options.TotalBudgetBytes is <= 0)
            failures.Add("TotalBudgetBytes must be positive when set.");
        if (options.HandoverDrainTimeout < options.HandoverGrace)
            failures.Add("HandoverDrainTimeoutSeconds must not be shorter than HandoverGraceMilliseconds.");
        if (options.OomRetryMinSeconds > options.OomRetryMaxSeconds)
            failures.Add("OomRetryMinSeconds must not exceed OomRetryMaxSeconds.");
        if (options.ReaderMode is { } mode && !Enum.IsDefined(mode))
            failures.Add("ReaderMode must be Polling, Interrupt or Adaptive.");
        if (options.ReaderMode is { } explicitMode && Enum.IsDefined(explicitMode)
            && explicitMode != ObservationReaderMode.Polling
            && options.IdlePollIntervalMilliseconds < options.PollIntervalMilliseconds)
            failures.Add("IdlePollIntervalMilliseconds must not be shorter than PollIntervalMilliseconds when ReaderMode is " +
                         "Interrupt or Adaptive.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

[OptionsValidator]
public sealed partial class WorkloadObservationReplicationOptionsAnnotationsValidator : IValidateOptions<WorkloadObservationReplicationOptions>;
