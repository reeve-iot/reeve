namespace Reeve.Application.Abstractions;

public interface IOwnedUnit
{
    Task StartAsync(CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);
}
