using Reeve.Application.Configuration;

namespace Reeve.Application.Authentication;

public interface IBackupCodeService
{
    Task<IReadOnlyList<string>> EnsureCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> StageEnsureCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> RegenerateAsync(Guid userId, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<int> GetRemainingCountAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> HasConfirmedFactorAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> HasUnusedCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> TryConsumeAsync(Guid userId, string rawCode, CancellationToken cancellationToken = default);

    Task<bool> PruneIfNoFactorsRemainAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> StagePruneIfNoFactorsRemainAsync(Guid userId, CancellationToken cancellationToken = default);
}
