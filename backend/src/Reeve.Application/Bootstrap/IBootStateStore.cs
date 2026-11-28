namespace Reeve.Application.Bootstrap;

public interface IBootStateStore
{
    Task<BootState> ReadAsync(CancellationToken cancellationToken = default);

    Task WriteAsync(BootState state, CancellationToken cancellationToken = default);
}
