namespace Reeve.Infrastructure.Configuration;

public sealed class DeviceIngestOptions
{
    public const string SectionName = "DeviceIngest";

    public TimeSpan BatchWindow { get; init; } = TimeSpan.FromMilliseconds(20);

    public long SinkQueueByteBudget { get; init; } = 16 * 1024 * 1024;
    public long ProcessQueueByteBudget { get; init; } = 256 * 1024 * 1024;
    public long RealtimeProcessQueueByteBudget { get; init; } = 64 * 1024 * 1024;
    public int QueueItemOverheadBytes { get; init; } = 1024;

    internal const int MinimalItemPayloadBytes = 256;

    internal bool QueueBudgetsAreValid() =>
        SinkQueueByteBudget >= 1024 && ProcessQueueByteBudget >= SinkQueueByteBudget
        && RealtimeProcessQueueByteBudget >= SinkQueueByteBudget
        && QueueItemOverheadBytes is >= 64 and <= 1024 * 1024
        && QueueItemOverheadBytes + (long)MinimalItemPayloadBytes <= SinkQueueByteBudget;
}
