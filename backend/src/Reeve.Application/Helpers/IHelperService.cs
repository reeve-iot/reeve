using Reeve.Contracts;

namespace Reeve.Application.Helpers;

public sealed record HelperCreateInput(
    Guid Id,
    Domain.Entities.HelperType Type,
    string Name,
    string DisplayName,
    string ValueJson,
    string ConfigJson,
    Guid? AttachedToLogicalDeviceId,
    Guid CreatedByUserId,
    string? ExpressionBody = null,
    int EvaluationDebounceMs = 100,
    string? ResultType = null);

public sealed record HelperUpdateInput(
    string DisplayName,
    string ConfigJson,
    string? ExpressionBody = null,
    int? EvaluationDebounceMs = null,
    string? ResultType = null,
    Domain.Entities.HelperType? Type = null,
    string? ValueJson = null);

public sealed record HelperValueChange(Guid Id, string ValueJson, DateTimeOffset UpdatedAtUtc, long Version = 0);

public abstract record HelperExpressionReads
{
    private HelperExpressionReads()
    {
    }

    public sealed record Devices(IReadOnlyCollection<Guid> Ids) : HelperExpressionReads;

    public sealed record UnknownId : HelperExpressionReads;
}

public delegate Task<IReadOnlySet<Guid>> HelperDeviceVisibility(
    IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);

public enum HelperNameFault
{
    None,
    Several,
}

public sealed record HelperNamedReference(string Device, string? Helper);

public abstract record HelperExpressionStorage
{
    private HelperExpressionStorage()
    {
    }

    public sealed record Stored(string Body) : HelperExpressionStorage;

    public sealed record Refused(HelperNamedReference Reference, HelperNameFault Fault) : HelperExpressionStorage;
}

public interface IHelperService
{
    Task<HelperDto> CreateAsync(HelperCreateInput input, CancellationToken cancellationToken);

    Task<HelperDto> UpdateAsync(Guid id, HelperUpdateInput input, CancellationToken cancellationToken);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken);

    Task<HelperDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyCollection<HelperDto>> ListAsync(Guid? attachedToLogicalDeviceId, CancellationToken cancellationToken);

    Task<IReadOnlyCollection<HelperDto>> ListReadingDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken);

    Task<HelperValueChange> SetValueAsync(Guid id, string valueJson, CancellationToken cancellationToken);

    Task<HelperValueChange> IncrementAsync(Guid id, long delta, CancellationToken cancellationToken);

    Task<HelperExpressionStorage> StoreExpressionAsync(
        string expressionBody, HelperDeviceVisibility visible, CancellationToken cancellationToken);

    Task<HelperExpressionReads> ReadsOfExpressionAsync(string expressionBody, CancellationToken cancellationToken);
}
