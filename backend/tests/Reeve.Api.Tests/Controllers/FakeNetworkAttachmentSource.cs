using System;
using System.Threading;
using System.Threading.Tasks;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Network;

namespace Reeve.Api.Tests.Controllers;

internal sealed class FakeNetworkAttachmentSource(WorkloadProviderId provider) : INetworkAttachmentSource
{
    public WorkloadProviderId Provider { get; } = provider;

    public int Calls { get; private set; }

    public Exception? Throws { get; set; }

    public WorkloadNetworkAttachmentListResponse Answer { get; set; } =
        new() { Provider = provider, Items = [] };

    public Task<WorkloadNetworkAttachmentListResponse> ListAsync(
        WorkloadOrchestratorSettings settings, CancellationToken cancellationToken)
    {
        Calls++;
        return Throws is null
            ? Task.FromResult(Answer)
            : Task.FromException<WorkloadNetworkAttachmentListResponse>(Throws);
    }

    public void Returns(params WorkloadNetworkAttachmentDto[] items) =>
        Answer = new WorkloadNetworkAttachmentListResponse { Provider = Provider, Items = items };

    public void Degrades(string reason) =>
        Answer = new WorkloadNetworkAttachmentListResponse
        {
            Provider = Provider,
            Items = [],
            UnavailableReason = reason,
        };

    public string DescribeMissing(string name) => $"'{name}' is not offered by this fake.";
}
