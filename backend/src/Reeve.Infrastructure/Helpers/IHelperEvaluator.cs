using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Helpers;

internal interface IHelperEvaluator
{
    Task<HelperEvaluation> EvaluateAsync(HelperDefinition helper, CancellationToken cancellationToken);
}

internal sealed record HelperDefinition(
    Guid Id,
    string Name,
    Guid? AttachedDeviceId,
    HelperType Type,
    string? ResultType,
    string? ExpressionBody,
    int DebounceMs);

internal sealed record HelperEvaluation(
    TimeSpan Debounce,
    HelperEvaluationStatus? Status = null,
    string? Detail = null,
    string? ValueJson = null,
    IReadOnlySet<Guid>? FreshDevices = null);
