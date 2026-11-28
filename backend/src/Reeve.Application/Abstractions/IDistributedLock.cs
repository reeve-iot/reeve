namespace Reeve.Application.Abstractions;

public interface IDistributedLock : IAsyncDisposable
{
    Task<bool> IsValidAsync(CancellationToken cancellationToken = default);
}
