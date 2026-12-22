namespace Reeve.Infrastructure.Automations.Marks;

public interface ITriggerMarks
{
    Task<bool> TryAdvanceAsync(Guid triggerId, DateTimeOffset handledUpToUtc, CancellationToken cancellationToken);

    Task<bool> TryTakeIntervalAsync(Guid triggerId, string subject, TimeSpan interval, CancellationToken cancellationToken);
}
