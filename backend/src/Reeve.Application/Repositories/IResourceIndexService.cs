using Reeve.Contracts;

namespace Reeve.Application.Repositories;

public interface IResourceIndexService
{
    Task<IReadOnlyCollection<ResourceIndexDto>> GetIndexesAsync(CancellationToken cancellationToken = default);
    Task<ResourceIndexDto> AddIndexAsync(Guid userId, AddResourceIndexRequest request, CancellationToken cancellationToken = default);
    Task<ResourceIndexDto> UpdateIndexAsync(Guid userId, Guid indexId, UpdateResourceIndexRequest request, CancellationToken cancellationToken = default);
    Task DeleteIndexAsync(Guid userId, Guid indexId, CancellationToken cancellationToken = default);
    Task SyncIndexAsync(Guid userId, Guid indexId, CancellationToken cancellationToken = default);
}

public sealed class ResourceIndexNotFoundException(Guid indexId)
    : Exception($"Resource index '{indexId}' was not found.")
{
    public Guid IndexId { get; } = indexId;
}

public sealed class InvalidResourceIndexUrlException(string url, string? reason = null, string? detail = null)
    : Exception(detail is null ? $"Resource index URL is not allowed: {url}" : $"Resource index URL is not allowed: {url}. {detail}")
{
    public string Url { get; } = url;

    public string? Reason { get; } = reason;
}
