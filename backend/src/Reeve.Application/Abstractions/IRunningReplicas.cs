namespace Reeve.Application.Abstractions;

public interface IRunningReplicas
{
    Task<IReadOnlySet<string>> ReadAsync(CancellationToken cancellationToken);
}
