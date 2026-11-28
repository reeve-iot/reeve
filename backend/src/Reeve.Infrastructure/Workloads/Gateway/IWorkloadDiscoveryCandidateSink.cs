using Reeve.Discovery.Contracts;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadDiscoveryCandidateSink
{
    bool TryEnqueue(DiscoveryCandidateEnvelope envelope);
}
