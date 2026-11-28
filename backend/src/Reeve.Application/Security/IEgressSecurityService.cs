using Reeve.Contracts;

namespace Reeve.Application.Security;

public interface IEgressSecurityService
{
    Task<IReadOnlyList<EgressAllowlistEntryResponse>> GetAllowlistAsync(Guid actorUserId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EgressAllowlistEntryResponse>> AddAllowlistAsync(Guid actorUserId, CreateEgressAllowlistRequest request, CancellationToken cancellationToken = default);
    Task<EgressAllowlistEntryResponse> UpdateAllowlistEntryAsync(Guid actorUserId, Guid id, UpdateEgressAllowlistEntryRequest request, CancellationToken cancellationToken = default);
    Task<DeleteEgressResult> DeleteAllowlistEntryAsync(Guid actorUserId, Guid id, CancellationToken cancellationToken = default);
    Task<UnblockEgressResult> UnblockAsync(Guid actorUserId, UnblockEgressRequest request, CancellationToken cancellationToken = default);
    Task<PaginatedBlockedEgressResponse> GetBlockedAsync(Guid actorUserId, BlockedEgressFilter filter, CancellationToken cancellationToken = default);

    Task ExportBlockedAsCsvAsync(Guid actorUserId, BlockedEgressFilter filter, Func<Stream> onAuthorized, CancellationToken cancellationToken = default);
}

public enum DeleteEgressResult { Deleted, NotFound }

public enum UnblockOutcome { Created, EventNotFound, NotFixable, PluginGrantRequired }

public sealed record UnblockEgressResult(
    UnblockOutcome Outcome,
    EgressAllowlistEntryResponse? Entry,
    string? PluginTypeId,
    Guid? PluginInstanceId,
    string? Message);

public sealed class EgressAllowlistEntryNotFoundException(Guid id)
    : Exception($"Egress allowlist entry '{id}' was not found.");
