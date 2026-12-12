using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Secrets;

public enum WorkloadStoredSecretBindOutcome
{
    Match,
    Mismatch,
    AlreadyReference,
    Unresolved,
    PolicyRefused,
    Unreadable,
    NotStoredValue,
    ConcurrentChange,
    ActiveUpdate,
    ValidationRefused,
    HostRefused,
}

public interface IWorkloadStoredSecretBinder
{
    Task<WorkloadStoredSecretBindOutcome> BindAsync(
        Guid workloadInstanceId,
        string parameterName,
        string reference,
        Guid actorUserId,
        CancellationToken cancellationToken = default);
}

public sealed class WorkloadStoredSecretBinder(
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadReconcileInputsProvider inputsProvider,
    SecretResolver resolver,
    ISecretProviderRegistry providers,
    IKnownSecretRegistry knownSecrets,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec codec,
    Reeve.Workloads.Abstractions.IWorkloadParameterEditService parameterEditService,
    IAuditWriter auditWriter,
    ILogger<WorkloadStoredSecretBinder> logger) : IWorkloadStoredSecretBinder
{
    public async Task<WorkloadStoredSecretBindOutcome> BindAsync(
        Guid workloadInstanceId,
        string parameterName,
        string reference,
        Guid actorUserId,
        CancellationToken cancellationToken = default)
    {
        var instance = await workloadInstances.GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        if (instance is null) return WorkloadStoredSecretBindOutcome.NotStoredValue;

        var inputs = await inputsProvider.GetInputsAsync(instance, cancellationToken).ConfigureAwait(false);
        if (inputs.Inputs is not { } workloadInputs
            || !workloadInputs.WorkloadManifest.Parameters.Any(parameter =>
                parameter.Name == parameterName && parameter.Type == Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadParameterType.Password))
            return WorkloadStoredSecretBindOutcome.NotStoredValue;

        var priorRefusal = TryReadStoredLiteral(instance, workloadInputs.WorkloadManifest, parameterName, out var prior);
        if (priorRefusal is { } priorOutcome) return priorOutcome;
        knownSecrets.Register($"workload:{workloadInstanceId:D}:{parameterName}", prior);

        SecretReference parsed;
        try
        {
            parsed = SecretReferenceParser.ParseReference(reference);
            _ = SecretResolver.ValidateProviderReference(providers, parsed);
        }
        catch (SecretProviderException ex)
        {
            return MapProviderFailure(ex);
        }

        try
        {
            var providerReference = reference["ref:".Length..];
            var resolved = await resolver.ResolveAsync(providerReference, cancellationToken).ConfigureAwait(false);
            knownSecrets.Register("secret-reference:" + reference, resolved.Value);

            if (StoredSecretMatchGuard.Evaluate(prior, resolved.Value) != StoredSecretMatchOutcome.Match)
                return WorkloadStoredSecretBindOutcome.Mismatch;

            WorkloadParameterEditResult edit;
            try
            {
                edit = await parameterEditService.RebindPasswordReferenceAsync(
                    workloadInstanceId, parameterName, expectedStoredLiteral: prior, reference: reference,
                    actorUserId: actorUserId, isVersionPinned: parsed.Version is not null, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var persisted = await workloadInstances.ReloadAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false);
                if (persisted is null || !IsBoundValue(persisted, workloadInputs.WorkloadManifest, parameterName, reference)) throw;
                logger.LogError(ex, "The workload secret reference was persisted but its library audit failed for instance {InstanceId}.", workloadInstanceId);
                await TryWriteBindAuditAsync(actorUserId, instance.GroupInstanceId, instance.WorkloadId, parameterName, reference)
                    .ConfigureAwait(false);
                return WorkloadStoredSecretBindOutcome.Match;
            }
            return await MapEditOutcomeAsync(edit, actorUserId, instance, parameterName, reference).ConfigureAwait(false);
        }
        catch (SecretProviderException ex)
        {
            return MapProviderFailure(ex);
        }
    }

    private static WorkloadStoredSecretBindOutcome MapProviderFailure(SecretProviderException ex) =>
        ex.Kind is SecretProviderFailureKind.InvalidReference or SecretProviderFailureKind.Forbidden or SecretProviderFailureKind.UnknownProvider
            ? WorkloadStoredSecretBindOutcome.PolicyRefused
            : WorkloadStoredSecretBindOutcome.Unresolved;

    private WorkloadStoredSecretBindOutcome? TryReadStoredLiteral(
        WorkloadInstance instance, WorkloadManifest manifest, string parameterName, out string prior)
    {
        prior = string.Empty;
        IReadOnlyDictionary<string, string?> stored;
        try
        {
            if (!instance.GetResolvedParameters().TryGetValue(parameterName, out var rawValue) || rawValue is null)
                return WorkloadStoredSecretBindOutcome.NotStoredValue;
            stored = codec.Unprotect(manifest,
                new Dictionary<string, string?> { [parameterName] = rawValue });
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException)
        {
            return WorkloadStoredSecretBindOutcome.Unreadable;
        }
        if (!stored.TryGetValue(parameterName, out var storedValue) || storedValue is null)
            return WorkloadStoredSecretBindOutcome.NotStoredValue;
        prior = storedValue;
        if (SecretReferenceParser.IsReference(storedValue)) return WorkloadStoredSecretBindOutcome.AlreadyReference;
        return null;
    }

    private async Task<WorkloadStoredSecretBindOutcome> MapEditOutcomeAsync(
        WorkloadParameterEditResult edit, Guid actorUserId, WorkloadInstance instance, string parameterName, string reference) =>
        edit.Outcome switch
        {
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.Success => await AuditBindAsync(
                actorUserId, instance.GroupInstanceId, instance.WorkloadId, parameterName, reference).ConfigureAwait(false),
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.PreconditionFailed when edit.FailureCode ==
                Reeve.Workloads.Abstractions.WorkloadParameterEditFailureCode.AlreadyReference => WorkloadStoredSecretBindOutcome.AlreadyReference,
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.PreconditionFailed => WorkloadStoredSecretBindOutcome.ConcurrentChange,
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.Conflict => WorkloadStoredSecretBindOutcome.ActiveUpdate,
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.NotFound => WorkloadStoredSecretBindOutcome.NotStoredValue,
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.ValidationFailed => WorkloadStoredSecretBindOutcome.ValidationRefused,
            Reeve.Workloads.Abstractions.WorkloadParameterEditOutcome.HostRefused => WorkloadStoredSecretBindOutcome.HostRefused,
            _ => throw new InvalidOperationException($"Unknown workload parameter edit outcome: {edit.Outcome}."),
        };

    private async Task<WorkloadStoredSecretBindOutcome> AuditBindAsync(
        Guid actorUserId, Guid groupId, string workload, string parameter, string reference)
    {
        await TryWriteBindAuditAsync(actorUserId, groupId, workload, parameter, reference).ConfigureAwait(false);
        return WorkloadStoredSecretBindOutcome.Match;
    }

    private async Task TryWriteBindAuditAsync(Guid actorUserId, Guid groupId, string workload, string parameter, string reference)
    {
        try
        {
            await WriteBindAuditAsync(actorUserId, groupId, workload, parameter, reference).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The workload secret reference was persisted but its host audit failed for group {GroupId}.", groupId);
        }
    }

    private Task WriteBindAuditAsync(Guid actorUserId, Guid groupId, string workload, string parameter, string reference)
        => auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", "PluginInstance", groupId,
            new { workload, field = parameter, reference }), CancellationToken.None);

    private bool IsBoundValue(WorkloadInstance persisted, WorkloadManifest manifest, string parameterName, string reference)
    {
        try
        {
            var clear = codec.Unprotect(manifest, persisted.GetResolvedParameters());
            return clear.TryGetValue(parameterName, out var value) && string.Equals(value, reference, StringComparison.Ordinal);
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException)
        {
            return false;
        }
    }

}
