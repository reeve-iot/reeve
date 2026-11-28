using Reeve.Contracts;

namespace Reeve.Application.Automations;

public interface IAutomationFolderService
{
    Task<IReadOnlyCollection<AutomationFolderResponse>> GetFoldersAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<AutomationFolderResponse> GetFolderAsync(Guid userId, Guid folderId, CancellationToken cancellationToken = default);
    Task<AutomationFolderResponse> CreateFolderAsync(Guid userId, CreateAutomationFolderRequest request, CancellationToken cancellationToken = default);
    Task<AutomationFolderResponse> UpdateFolderAsync(Guid userId, Guid folderId, UpdateAutomationFolderRequest request, CancellationToken cancellationToken = default);
    Task DeleteFolderAsync(Guid userId, Guid folderId, CancellationToken cancellationToken = default);
}
