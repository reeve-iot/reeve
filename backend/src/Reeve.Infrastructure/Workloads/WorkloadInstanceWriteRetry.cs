using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

internal static class WorkloadInstanceWriteRetry
{
    private const int MaxAttempts = 3;

    public static async Task<bool> ExecuteAsync(
        IWorkloadInstanceRepository repository,
        IReadOnlyCollection<Guid> instanceIds,
        Func<Task<bool>> write,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (await write().ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (WorkloadConcurrencyConflictException conflict)
            {
                if (attempt >= MaxAttempts || conflict.EntityId != Guid.Empty && !instanceIds.Contains(conflict.EntityId))
                {
                    await ReloadGroupAsync(repository, instanceIds, conflict.EntityId, cancellationToken).ConfigureAwait(false);
                    throw;
                }
            }

            if (attempt >= MaxAttempts)
            {
                await ReloadGroupAsync(repository, instanceIds, Guid.Empty, cancellationToken).ConfigureAwait(false);
                return false;
            }

            await ReloadGroupAsync(repository, instanceIds, Guid.Empty, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ReloadGroupAsync(
        IWorkloadInstanceRepository repository,
        IReadOnlyCollection<Guid> instanceIds,
        Guid conflictId,
        CancellationToken cancellationToken)
    {
        foreach (var id in instanceIds.Append(conflictId).Where(id => id != Guid.Empty).Distinct())
        {
            await repository.ReloadAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }
}
