using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads.Consent;

public sealed class WorkloadHostBootStep(
    IServiceScopeFactory scopes,
    ILogger<WorkloadHostBootStep> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        await RunPassAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RunPassAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            await AdoptModulesAsync(services, cancellationToken).ConfigureAwait(false);
            await PinConsentedAttachmentsAsync(services, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Adopting the modules or pinning their consented attachments at boot failed; consent enforcement runs regardless.");
        }

        await services.GetRequiredService<IWorkloadConsentEnforcer>().EnforceAllAsync(cancellationToken).ConfigureAwait(false);
        await services.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationConsentEnforcer>()
            .EnforceAllAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task AdoptModulesAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<ReeveDbContext>();
        var lifecycle = services.GetRequiredService<IWorkloadLifecycleService>();
        var applicationTypes = services.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationTypeCatalog>();
        var rows = await services.GetRequiredService<IWorkloadInstanceRepository>().ListAllAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var moduleId in rows.Select(row => row.GroupId)
                     .Where(groupId => applicationTypes.Find(groupId) is null)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (sourceKey, version) = await WorkloadInstallSource.ResolveAsync(db, moduleId, cancellationToken)
                .ConfigureAwait(false);
            var outcome = await lifecycle.AdoptGroupAsync(moduleId, sourceKey, version, cancellationToken)
                .ConfigureAwait(false);
            if (outcome is WorkloadGroupAdoptOutcome.VersionMismatch or WorkloadGroupAdoptOutcome.SourceMismatch)
            {
                logger.LogWarning(
                    "Module '{ModuleId}' has a module row that disagrees with Reeve's record ({Outcome}: source {SourceKey}, version {Version}).",
                    moduleId, outcome, sourceKey, version ?? "(bundled)");
            }
        }
    }

    private async Task PinConsentedAttachmentsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var consentStore = services.GetRequiredService<IDeploymentConsentStore>();
        var requirements = services.GetRequiredService<IWorkloadRequirementsService>();
        var lifecycle = services.GetRequiredService<IWorkloadLifecycleService>();
        var attachmentPins = services.GetRequiredService<IAttachmentPinBuilder>();
        var repository = services.GetRequiredService<IWorkloadInstanceRepository>();
        var rows = await repository.ListAllAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows.Where(row => row.State != WorkloadInstanceState.Terminating
                                              && row.ReadAttachmentPin().Value is null))
        {
            try
            {
                var converged = await WorkloadInstanceWriteRetry.ExecuteAsync(repository, [row.Id], () =>
                    PinConsentedAttachmentsOfAsync(
                        row.Id, repository, consentStore, requirements, lifecycle, attachmentPins, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (!converged)
                {
                    logger.LogError("Pinning the consented attachments of workload {InstanceId} did not converge after retries.", row.Id);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Pinning the consented attachments of workload {InstanceId} failed; boot consent enforcement will continue.", row.Id);
            }
        }
    }

    private static async Task<bool> PinConsentedAttachmentsOfAsync(
        Guid rowId,
        IWorkloadInstanceRepository repository,
        IDeploymentConsentStore consentStore,
        IWorkloadRequirementsService requirements,
        IWorkloadLifecycleService lifecycle,
        IAttachmentPinBuilder attachmentPins,
        CancellationToken cancellationToken)
    {
        var current = await repository.GetByIdAsync(rowId, cancellationToken).ConfigureAwait(false);
        if (current is null || current.State == WorkloadInstanceState.Terminating
            || current.ReadAttachmentPin().Value is not null)
        {
            return true;
        }

        var grant = await consentStore.GetEffectiveGrantAsync(current.GroupId, cancellationToken).ConfigureAwait(false);
        if (grant?.ConsentedProfile?.AttachmentNames.TryGetValue(current.WorkloadId, out var names) != true
            || names is not { Count: > 0 })
        {
            return true;
        }

        var read = await requirements.ForParameterEditAsync(current.Id, NoValues, cancellationToken).ConfigureAwait(false);
        if (read.Status != WorkloadRequirementsStatus.Found
            || !read.Read!.After.TryGetValue(current.WorkloadId, out var desired)
            || desired.NetworkMode != WorkloadNetworkMode.OperatorNetwork)
        {
            return true;
        }

        var pins = await attachmentPins
            .PinsAsync(new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [current.WorkloadId] = names }, cancellationToken)
            .ConfigureAwait(false);
        await lifecycle.PinAttachmentAsync(current.Id, pins[current.WorkloadId], cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static readonly IReadOnlyDictionary<string, string?> NoValues =
        new Dictionary<string, string?>(StringComparer.Ordinal);
}
