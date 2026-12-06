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

public sealed partial class PinnedNetworkDriftReader(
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
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedAttachments = string.Join(", ", pin.AttachmentNames);
                LogAttachmentReadFailed(logger, exception, instance.Id, loggedAttachments);
            }
            return null;
        }

        if (existence is not { Status: WorkloadAttachmentExistenceStatus.Read, MissingAttachments: { Count: > 0 } missing })
        {
            return null;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var loggedAttachments = string.Join(", ", missing);
            LogPinnedAttachmentsMissing(logger, instance.Id, loggedAttachments);
        }
        return new PinnedNetworkDrift(missing);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload {InstanceId}: whether {Attachments} exist could not be read.")]
    private static partial void LogAttachmentReadFailed(ILogger logger, Exception exception, Guid instanceId, string attachments);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload {InstanceId}: pinned {Attachments} no longer exist.")]
    private static partial void LogPinnedAttachmentsMissing(ILogger logger, Guid instanceId, string attachments);
}
