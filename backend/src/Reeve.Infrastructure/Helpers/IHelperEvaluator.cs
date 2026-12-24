namespace Reeve.Infrastructure.Helpers;

internal interface IHelperEvaluator
{
    Task<TimeSpan> EvaluateAsync(Guid helperId, CancellationToken cancellationToken);
}
