using Reeve.Contracts;

namespace Reeve.Application.Abstractions;

public interface IWorkflowBundleService
{
    Task<byte[]> ExportBundleAsync(
        Guid userId,
        IReadOnlyCollection<Guid> workflowIds,
        IReadOnlyCollection<Guid> sceneIds,
        CancellationToken cancellationToken = default);

    Task<BundleImportValidationResult> ValidateBundleAsync(
        byte[] bundleData,
        CancellationToken cancellationToken = default);

    Task<BundleBulkImportResult> ImportBundleAsync(
        Guid userId,
        byte[] bundleData,
        BundleImportRequest importRequest,
        CancellationToken cancellationToken = default);
}
