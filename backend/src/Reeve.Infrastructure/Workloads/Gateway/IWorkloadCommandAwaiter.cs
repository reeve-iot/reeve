using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadCommandAwaiter
{
    IWorkloadCommandWaiter RegisterWaiter(Guid instanceId, Guid correlationId);

    bool TryComplete(Guid instanceId, AdapterCommandResponse response);
}

public interface IWorkloadCommandWaiter : IDisposable
{
    Task<AdapterCommandResponse> Completion { get; }
}
