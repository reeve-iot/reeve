namespace Reeve.Infrastructure.Helpers;

public interface ILiveHelperValues
{
    Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAsync(IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, HelperReading>> ReadAnsweringAsync(
        IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken);

    Task<HelperAnswer> SetAsync(Guid helperId, string valueJson, CancellationToken cancellationToken);

    Task<HelperAnswer> IncrementAsync(Guid helperId, long delta, CancellationToken cancellationToken);

    Task ResetAsync(IReadOnlyCollection<Guid> helperIds);

    Task AttachAsync(Guid helperId, Guid executionId, long waitSequence);

    Task DetachAsync(Guid helperId, Guid executionId, long waitSequence);
}
