using Reeve.Application.Configuration;

namespace Reeve.Application.Authentication;

public interface IBackupCodeService
{
    Task<IReadOnlyList<string>> EnsureCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> StageEnsureCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> RegenerateAsync(Guid userId, Func<bool>? commitGate = null, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<int> GetRemainingCountAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> HasConfirmedFactorAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> HasUnusedCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> TryConsumeAsync(Guid userId, string rawCode, CancellationToken cancellationToken = default);

    Task<bool> PruneIfNoFactorsRemainAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> StagePruneIfNoFactorsRemainAsync(Guid userId, CancellationToken cancellationToken = default);
}
