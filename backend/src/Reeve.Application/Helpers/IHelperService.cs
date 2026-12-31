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

public sealed record HelperValueChange(Guid Id, string ValueJson, DateTimeOffset UpdatedAtUtc);

public interface IHelperService
{
    Task<HelperDto> CreateAsync(HelperCreateInput input, CancellationToken cancellationToken);

    Task<HelperDto> UpdateAsync(Guid id, HelperUpdateInput input, CancellationToken cancellationToken);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken);

    Task<HelperDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyCollection<HelperDto>> ListAsync(Guid? attachedToLogicalDeviceId, CancellationToken cancellationToken);

    /// <summary>The helpers whose expressions type the device's current friendly name; none for an unknown device.</summary>
    Task<IReadOnlyCollection<HelperDto>> ListReadingDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken);

    Task<HelperValueChange> SetValueAsync(Guid id, string valueJson, CancellationToken cancellationToken);

    Task<HelperValueChange> IncrementAsync(Guid id, long delta, CancellationToken cancellationToken);

    /// <summary>
    /// The live logical devices an expression reads, by the friendly names in its <c>device.</c>, <c>deviceRaw.</c> and
    /// <c>helper.&lt;device&gt;.</c> paths. An expression that does not parse reads nothing.
    /// </summary>
    Task<IReadOnlyCollection<Guid>> ReferencedDeviceIdsAsync(string expressionBody, CancellationToken cancellationToken);
}
