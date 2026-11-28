namespace Reeve.Application.Workloads;

public interface IWorkloadSessionResyncRequester
{
    ValueTask<int> RequestResyncAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default);
}
