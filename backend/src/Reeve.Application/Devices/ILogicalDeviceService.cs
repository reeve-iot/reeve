using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;

namespace Reeve.Application.Devices;

public interface ILogicalDeviceService
{
    Task<LogicalDeviceDto> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SourceRemovalNoticeDto>> GetRemovalNoticesAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SourceRemovalNoticeDto>> GetSourceRemovalNoticesAsync(Guid sourceId, CancellationToken cancellationToken = default);

    Task<PagedResult<LogicalDeviceDto>> ListAsync(LogicalDeviceListFilter filter, CancellationToken cancellationToken = default);

    Task<Guid> MergeAsync(Guid targetId, Guid sourceLogicalDeviceId, CancellationToken cancellationToken = default);

    Task<DetachedLogicalDeviceDto> DetachSourceAsync(Guid logicalDeviceId, Guid sourceId, CancellationToken cancellationToken = default);

    Task PromotePrimaryAsync(Guid logicalDeviceId, Guid sourceId, CancellationToken cancellationToken = default);

    Task SetFailoverPolicyAsync(Guid logicalDeviceId, FailoverPolicy policy, CancellationToken cancellationToken = default);

    Task SetBasicTilePreferencesAsync(Guid logicalDeviceId, BasicTilePreferencesDto preferences, CancellationToken cancellationToken = default);

    Task SetAverageTemperatureExclusionAsync(Guid logicalDeviceId, bool exclude, CancellationToken cancellationToken = default);

    Task ReorderPrioritiesAsync(Guid logicalDeviceId, IReadOnlyList<Guid> orderedSourceIds, CancellationToken cancellationToken = default);

    Task RenameAsync(Guid logicalDeviceId, string friendlyName, CancellationToken cancellationToken = default);

    Task AssignRoomAsync(Guid logicalDeviceId, Guid? roomId, CancellationToken cancellationToken = default);

    Task RemoveAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default);

    Task<RemovePhysicalDeviceResponse> RemoveSourceAsync(Guid sourceId, CancellationToken cancellationToken = default);

    Task RenameSourceAsync(Guid sourceId, string? friendlyName, CancellationToken cancellationToken = default);

    Task RenameSourceChannelsAsync(Guid sourceId, IReadOnlyDictionary<string, string?> channelNames, CancellationToken cancellationToken = default);

    Task<Guid?> GetActiveSourceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MergeSuggestionDto>> GetMergeSuggestionsAsync(CancellationToken cancellationToken = default);

    Task DismissMergeSuggestionAsync(Guid suggestionId, CancellationToken cancellationToken = default);
}
