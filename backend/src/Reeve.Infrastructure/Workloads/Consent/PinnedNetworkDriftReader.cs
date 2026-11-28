using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Workloads.Consent;

public sealed record PinnedNetworkDrift(IReadOnlyList<string> Attachments)
{
    public string Explanation =>
        $"{string.Join(", ", Attachments.Select(name => $"'{name}'"))} {(Attachments.Count == 1 ? "no longer exists" : "no longer exist")}, so Reeve will not apply this "
        + "workload until it does. Recreate the attachment; the workload resumes by itself, and saving does not release it.";
}

public interface IPinnedNetworkDriftReader
{
    Task<PinnedNetworkDrift?> ReadAsync(
        WorkloadInstance instance,
        WorkloadAttachmentPin? fallback,
        WorkloadProviderId provider,
        CancellationToken cancellationToken);
}

public sealed class PinnedNetworkDriftReader(
    IWorkloadProviderRegistry providers,
    ILogger<PinnedNetworkDriftReader> logger) : IPinnedNetworkDriftReader
{
    public async Task<PinnedNetworkDrift?> ReadAsync(
        WorkloadInstance instance,
        WorkloadAttachmentPin? fallback,
        WorkloadProviderId provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if ((instance.ReadAttachmentPin().Value ?? fallback) is not { Mode: WorkloadNetworkMode.OperatorNetwork, AttachmentNames.Count: > 0 } pin
            || providers.TryResolve(provider) is not { } resolved)
        {
            return null;
        }

        WorkloadAttachmentExistence existence;
        try
        {
            existence = await resolved.GetAttachmentExistenceAsync(pin.AttachmentNames, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(exception,
                "Workload {InstanceId}: whether {Attachments} exist could not be read.",
                instance.Id, string.Join(", ", pin.AttachmentNames));
            return null;
        }

        if (existence is not { Status: WorkloadAttachmentExistenceStatus.Read, MissingAttachments: { Count: > 0 } missing })
        {
            return null;
        }

        logger.LogInformation(
            "Workload {InstanceId}: pinned {Attachments} no longer exist.",
            instance.Id, string.Join(", ", missing));
        return new PinnedNetworkDrift(missing);
    }
}
