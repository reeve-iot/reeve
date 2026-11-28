namespace Reeve.Application.Generations;

public interface IConfigActionRunner
{
    Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken);
}
