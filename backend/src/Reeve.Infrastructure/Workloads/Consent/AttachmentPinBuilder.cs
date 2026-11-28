using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Network;

namespace Reeve.Infrastructure.Workloads.Consent;

public interface IAttachmentPinBuilder
{
    Task<IReadOnlyDictionary<string, WorkloadAttachmentPin>> PinsAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> namesByWorkload, CancellationToken ct);
}

public sealed class AttachmentPinBuilder : IAttachmentPinBuilder
{
    public Task<IReadOnlyDictionary<string, WorkloadAttachmentPin>> PinsAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> namesByWorkload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(namesByWorkload);
        var pins = new Dictionary<string, WorkloadAttachmentPin>(StringComparer.Ordinal);
        foreach (var (workloadId, names) in namesByWorkload)
        {
            if (names is { Count: > 0 })
            {
                pins[workloadId] = new WorkloadAttachmentPin
                {
                    Mode = WorkloadNetworkMode.OperatorNetwork,
                    AttachmentNames = names,
                };
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, WorkloadAttachmentPin>>(pins);
    }
}
