using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Workloads.Consent;

public sealed partial class WorkloadHostBootStep(
    IServiceScopeFactory scopes,
    IManagedWorkloadSettings managed,
    IHostApplicationLifetime lifetime,
    ILogger<WorkloadHostBootStep> logger) : IHostedService
{
    private readonly CancellationTokenSource stopping = new();
    private Task resumed = Task.CompletedTask;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var heldFor = HeldFor();
        using (var scope = scopes.CreateScope())
        {
            await RunPassAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
        }

        if (heldFor.Length > 0) resumed = RunOnceServingAsync(heldFor, stopping.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await resumed.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private string[] HeldFor() =>
        new[]
            {
                (Feature: FeatureKeys.WorkloadProviders, Managed: managed.ProvidersManaged),
                (Feature: FeatureKeys.WorkloadOrchestrator, Managed: managed.OrchestratorManaged),
            }
            .Where(item => item.Managed && managed.NotServedReason(item.Feature) is not null)
            .Select(item => item.Feature)
            .ToArray();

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

    private async Task RunOnceServingAsync(string[] heldFor, CancellationToken stop)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var phase = scope.ServiceProvider.GetRequiredService<IReplicaPhase>();
            var seen = phase.Current;
            while (seen != ReplicaPhase.Serving)
            {
                if (seen is ReplicaPhase.Draining or ReplicaPhase.Exited) return;
                seen = await phase.WaitForChangeAsync(seen, stop).ConfigureAwait(false);
            }

            if (logger.IsEnabled(LogLevel.Information))
            {
                var features = string.Join(", ", heldFor);
                LogManagedSettingsServed(logger, features);
            }
            await RunPassAsync(scope.ServiceProvider, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "The workload boot pass held at boot could not enforce or hold the consent of every module; the replica stops.");
            lifetime.StopApplication();
        }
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

    [LoggerMessage(Level = LogLevel.Information, Message = "The replica serves the managed workload settings ({Features}) now; the boot pass held for them runs again.")]
    private static partial void LogManagedSettingsServed(ILogger logger, string features);
}
