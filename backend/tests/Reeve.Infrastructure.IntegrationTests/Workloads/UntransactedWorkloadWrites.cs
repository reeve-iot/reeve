using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

internal sealed class UntransactedWorkloadWrites : IWorkloadWriteTransaction
{
    public Task<T> RunAsync<T>(Func<Task<T>> write, Func<T, bool> keeps, CancellationToken cancellationToken) => write();
}
