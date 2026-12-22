using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Reeve.Api.Http;
using Reeve.Application.Authentication;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using PluginInstance = Reeve.Domain.Entities.PluginInstance;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/secrets/stored-values")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class StoredSecretsController(
    ReeveDbContext db,
    PluginRegistry plugins,
    IntegrationSettingsStore settings,
    SecretResolver freshResolver,
    ISecretProviderRegistry providers,
    Reeve.Application.Authorization.IAuthorizationService authorization,
    IStepUpService stepUp,
    IAuditWriter audit,
    ISystemClock clock,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstances,
    Reeve.Workloads.Abstractions.IWorkloadReconcileInputsProvider workloadInputs,
    IWorkloadStoredSecretBinder workloadSecretBinder,
    IKnownSecretRegistry knownSecrets,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadSecretCodec,
    IDeploymentCapabilities deploymentCapabilities) : ReeveControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        if (!await IsAllowedAsync(userId, ct)) return Forbid();
        var items = new List<StoredSecretInventoryItemDto>();
        var instances = await db.PluginInstances.AsNoTracking().OrderBy(row => row.DisplayName).ToListAsync(ct);
        await AddPluginItemsAsync(items, instances, ct);
        var pluginNames = instances.ToDictionary(row => row.Id, row => row.DisplayName);
        await AddWorkloadItemsAsync(items, pluginNames, ct);
        return Ok(items);
    }

    private async Task AddPluginItemsAsync(List<StoredSecretInventoryItemDto> items, List<PluginInstance> instances, CancellationToken ct)
    {
        foreach (var instance in instances)
        {
            var raw = new Dictionary<string, string>(await settings.GetRawInstanceConfigAsync(instance.Id, ct), StringComparer.OrdinalIgnoreCase);
            var readable = await settings.ReadInstanceConfigAsync(instance.Id, ct);
            var fields = SecretFields(instance.PluginTypeId, instance.SensitiveFieldNamesJson, readable.ProtectedFields);
            if (fields.Length == 0) continue;
            foreach (var field in fields)
            {
                if (PluginSecretItem(instance, field, raw, readable) is { } item) items.Add(item);
            }
        }
    }

    private static StoredSecretInventoryItemDto? PluginSecretItem(PluginInstance instance, string field,
        Dictionary<string, string> raw, InstanceConfigReadResult readable)
    {
        if (!raw.TryGetValue(field, out var value) || string.IsNullOrWhiteSpace(value)) return null;
        if (readable.Config.TryGetValue(field, out var plainValue) && SecretReferenceParser.IsReference(plainValue)) return null;
        if (SecretReferenceParser.IsReference(value)) return null;
        var hasReadableValue = readable.Config.TryGetValue(field, out plainValue);
        return new StoredSecretInventoryItemDto(
            new StoredSecretLocationDto(StoredSecretLocationKinds.Plugin, instance.Id, field), instance.DisplayName,
            instance.PluginTypeId, instance.PluginTypeId, null,
            hasReadableValue && !string.IsNullOrEmpty(plainValue) ? StoredSecretStatuses.StoredValue : StoredSecretStatuses.Unreadable);
    }

    private async Task AddWorkloadItemsAsync(List<StoredSecretInventoryItemDto> items, Dictionary<Guid, string> pluginNames, CancellationToken ct)
    {
        foreach (var workload in await workloadInstances.ListAllAsync(ct))
        {
            if (!pluginNames.TryGetValue(workload.GroupInstanceId, out var groupName)) continue;
            var resolved = await workloadInputs.GetInputsAsync(workload, ct);
            if (resolved.Inputs is not { } inputs) continue;
            var passwordNames = inputs.WorkloadManifest.Parameters
                .Where(parameter => parameter.Type == Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadParameterType.Password)
                .Select(parameter => parameter.Name);
            var rawParameters = workload.GetResolvedParameters();
            foreach (var parameterName in passwordNames)
            {
                if (!rawParameters.TryGetValue(parameterName, out var rawValue) || rawValue is null) continue;
                if (WorkloadSecretItem(workload, inputs.WorkloadManifest, groupName, parameterName, rawValue) is { } item) items.Add(item);
            }
        }
    }

    private StoredSecretInventoryItemDto? WorkloadSecretItem(WorkloadInstance workload,
        WorkloadManifest manifest, string groupName, string parameterName, string rawValue)
    {
        IReadOnlyDictionary<string, string?> parameters;
        try
        {
            parameters = workloadSecretCodec.Unprotect(manifest,
                new Dictionary<string, string?> { [parameterName] = rawValue });
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException)
        {
            return WorkloadItem(workload, groupName, parameterName, StoredSecretStatuses.Unreadable);
        }
        if (!parameters.TryGetValue(parameterName, out var value) || string.IsNullOrEmpty(value) || SecretReferenceParser.IsReference(value)) return null;
        return WorkloadItem(workload, groupName, parameterName, StoredSecretStatuses.StoredValue);
    }

    private static StoredSecretInventoryItemDto WorkloadItem(WorkloadInstance workload,
        string groupName, string parameterName, string status) =>
        new(new StoredSecretLocationDto(StoredSecretLocationKinds.Workload, workload.Id, parameterName)
            {
                WorkloadId = workload.Id,
                GroupName = groupName,
                ParameterName = parameterName,
            },
            groupName, groupName, null, workload.WorkloadId, status);

    [HttpPost("reveal")]
    [EnableRateLimiting("2fa-step-up")]
    [NoResponseCompression]
    public async Task<IActionResult> Reveal([FromBody] StoredSecretRevealRequestDto request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        if (!await IsAllowedAsync(userId, ct)) return Forbid();
        deploymentCapabilities.Ensure(CapabilitySwitches.SecretReveal, CapabilityCaller.Actor, "Revealing a stored secret value is refused.");
        if (!await stepUp.TryRedeemAsync(request.StepUpToken, userId, StepUpPurpose.RevealSecret, ct))
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "step_up_required"));
        if (request.Location.Kind == StoredSecretLocationKinds.Workload)
            return await RevealWorkloadAsync(request, userId, ct);
        if (request.Location.Kind != StoredSecretLocationKinds.Plugin) return NotFound();
        var instance = request.Location.InstanceId is { } instanceId
            ? await db.PluginInstances.AsNoTracking().SingleOrDefaultAsync(row => row.Id == instanceId, ct)
            : null;
        if (instance is null || request.Location.FieldName is not { } fieldName) return NotFound();
        var readable = await settings.ReadInstanceConfigAsync(instance.Id, ct);
        if (!SecretFields(instance.PluginTypeId, instance.SensitiveFieldNamesJson, readable.ProtectedFields).Contains(fieldName, StringComparer.OrdinalIgnoreCase))
            return NotFound();
        if (!readable.Config.TryGetValue(fieldName, out var value) || SecretReferenceParser.IsReference(value))
            return Conflict(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.NotStoredValue));
        knownSecrets.Register($"integration:{instance.Id:D}:{fieldName}", value);
        await WriteRevealAuditAsync(userId, "PluginInstance", instance.Id, new { field = fieldName }, ct);
        return Ok(new StoredSecretRevealResponseDto(value));
    }

    private async Task<IActionResult> RevealWorkloadAsync(StoredSecretRevealRequestDto request, Guid userId, CancellationToken ct)
    {
        var workloadId = request.Location.WorkloadId ?? request.Location.InstanceId ?? Guid.Empty;
        var workload = await workloadInstances.GetByIdAsync(workloadId, ct);
        if (workload is null) return NotFound();
        var inputs = await workloadInputs.GetInputsAsync(workload, ct);
        var isPassword = inputs.Inputs?.WorkloadManifest.Parameters.Any(parameter =>
            parameter.Name == (request.Location.ParameterName ?? request.Location.FieldName)
            && parameter.Type == Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadParameterType.Password) == true;
        if (!isPassword) return NotFound();
        var parameterName = request.Location.ParameterName ?? request.Location.FieldName ?? string.Empty;
        var rawParameters = workload.GetResolvedParameters();
        if (!rawParameters.TryGetValue(parameterName, out var rawValue) || rawValue is null)
            return Conflict(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.NotStoredValue));
        IReadOnlyDictionary<string, string?> parameters;
        try
        {
            parameters = workloadSecretCodec.Unprotect(inputs.Inputs!.WorkloadManifest,
                new Dictionary<string, string?> { [parameterName] = rawValue });
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException)
        {
            return Conflict(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.Unreadable));
        }
        if (!parameters.TryGetValue(parameterName, out var workloadValue) || workloadValue is null || SecretReferenceParser.IsReference(workloadValue))
            return Conflict(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.NotStoredValue));
        knownSecrets.Register($"workload:{workload.Id:D}:{parameterName}", workloadValue);
        await WriteRevealAuditAsync(userId, "WorkloadInstance", workload.Id, new { parameter = parameterName }, ct);
        return Ok(new StoredSecretRevealResponseDto(workloadValue));
    }

    [HttpPost("bind")]
    [EnableRateLimiting("secrets-bind")]
    public async Task<IActionResult> Bind([FromBody] StoredSecretBindRequestDto request, CancellationToken ct)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        if (!await IsAllowedAsync(userId, ct)) return Forbid();
        if (request.Location.Kind == StoredSecretLocationKinds.Workload)
            return await BindWorkloadAsync(request, userId, ct);
        if (request.Location.Kind != StoredSecretLocationKinds.Plugin) return Ok(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.Unsupported));
        var instance = request.Location.InstanceId is { } instanceId
            ? await db.PluginInstances.SingleOrDefaultAsync(row => row.Id == instanceId, ct)
            : null;
        if (instance is null || request.Location.FieldName is not { } fieldName) return Ok(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.NotStoredValue));
        var readable = await settings.ReadInstanceConfigAsync(instance.Id, ct);
        var fields = SecretFields(instance.PluginTypeId, instance.SensitiveFieldNamesJson, readable.ProtectedFields);
        if (!fields.Contains(fieldName, StringComparer.OrdinalIgnoreCase))
            return Ok(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.PolicyRefused));
        try
        {
            _ = SecretReferenceBindingPolicy.Validate(request.Reference, fieldName,
                plugins.Find(instance.PluginTypeId)?.ConfigurationSchema.ToArray() ?? [], providers,
                ParseNames(instance.SensitiveFieldNamesJson));
        }
        catch (SecretReferenceRefusedException ex)
        {
            return Ok(new StoredSecretBindResponseDto(PluginBindFailureOutcome(ex.Kind)));
        }
        try
        {
            var providerReference = request.Reference["ref:".Length..];
            var resolved = await freshResolver.ResolveAsync(providerReference, ct);
            knownSecrets.Register("secret-reference:" + request.Reference, resolved.Value);
            var outcome = await settings.ReplaceStoredSecretWithReferenceAsync(instance.Id, fieldName,
                request.Reference, resolved.Value, userId, clock.UtcNow, ct);
            return Ok(new StoredSecretBindResponseDto(ToWire(outcome)));
        }
        catch (SecretProviderException ex)
        {
            await audit.WriteAsync(new AuditEntry(userId, "secrets.resolve_failed", "PluginInstance", instance.Id,
                new { field = fieldName, reference = request.Reference, failureKind = ex.Kind.ToString() }), ct);
            return Ok(new StoredSecretBindResponseDto(PluginBindFailureOutcome(ex.Kind)));
        }
    }

    private async Task<IActionResult> BindWorkloadAsync(StoredSecretBindRequestDto request, Guid userId, CancellationToken ct)
    {
        var outcome = await workloadSecretBinder.BindAsync(
            request.Location.WorkloadId ?? request.Location.InstanceId ?? Guid.Empty,
            request.Location.ParameterName ?? request.Location.FieldName ?? string.Empty,
            request.Reference,
            userId,
            ct);
        if (outcome == WorkloadStoredSecretBindOutcome.Unreadable)
        {
            await audit.WriteAsync(new AuditEntry(userId, "secrets.resolve_failed", "WorkloadInstance",
                request.Location.WorkloadId ?? request.Location.InstanceId,
                new
                {
                    parameter = request.Location.ParameterName ?? request.Location.FieldName,
                    failureKind = "unreadable",
                }), ct);
            return Conflict(new StoredSecretBindResponseDto(StoredSecretBindOutcomes.Unreadable));
        }
        if (outcome == WorkloadStoredSecretBindOutcome.Unresolved)
        {
            var parsedReference = SecretReferenceParser.ParseReference(request.Reference);
            await audit.WriteAsync(new AuditEntry(userId, "secrets.resolve_failed", "WorkloadInstance",
                request.Location.WorkloadId ?? request.Location.InstanceId,
                new
                {
                    parameter = request.Location.ParameterName ?? request.Location.FieldName,
                    failureKind = "unresolved",
                    providerId = parsedReference.ProviderId,
                    path = parsedReference.Path,
                }), ct);
        }
        return Ok(new StoredSecretBindResponseDto(ToWire(outcome)));
    }

    private async Task<bool> IsAllowedAsync(Guid userId, CancellationToken ct)
    {
        try { await authorization.EnsurePermissionAsync(userId, PermissionCodes.SecretsBind, ct); return true; }
        catch (PermissionDeniedException) { return false; }
    }

    private string[] SecretFields(string pluginTypeId, string? recordedJson, IReadOnlySet<string>? protectedFields = null)
    {
        var schema = plugins.Find(pluginTypeId)?.ConfigurationSchema;
        return SecretBearingFields.Of(schema, ParseNames(recordedJson)).Names
            .Concat(protectedFields ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task WriteRevealAuditAsync(Guid userId, string entityType, Guid entityId, object metadata, CancellationToken ct)
    {
        db.AuditEntries.Add(new Reeve.Domain.Entities.AuditEntry(Guid.NewGuid(), userId, "secrets.reveal", entityType,
            $"secrets.reveal on {entityType} ({entityId})", JsonSerializer.Serialize(metadata), clock.UtcNow));
        await db.SaveChangesAsync(ct);
    }

    private static string[] ParseNames(string? json)
    {
        try { return string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static string ToWire(StoredSecretMatchOutcome outcome) => outcome switch
    {
        StoredSecretMatchOutcome.Match => StoredSecretBindOutcomes.Match,
        StoredSecretMatchOutcome.Mismatch => StoredSecretBindOutcomes.Mismatch,
        StoredSecretMatchOutcome.AlreadyReference => StoredSecretBindOutcomes.AlreadyReference,
        StoredSecretMatchOutcome.ConcurrentChange => StoredSecretBindOutcomes.ConcurrentChange,
        _ => StoredSecretBindOutcomes.NotStoredValue,
    };

    private static string ToWire(WorkloadStoredSecretBindOutcome outcome) => outcome switch
    {
        WorkloadStoredSecretBindOutcome.Mismatch => StoredSecretBindOutcomes.Mismatch,
        WorkloadStoredSecretBindOutcome.Match => StoredSecretBindOutcomes.Match,
        WorkloadStoredSecretBindOutcome.ConcurrentChange => StoredSecretBindOutcomes.ConcurrentChange,
        WorkloadStoredSecretBindOutcome.AlreadyReference => StoredSecretBindOutcomes.AlreadyReference,
        WorkloadStoredSecretBindOutcome.ActiveUpdate => StoredSecretBindOutcomes.ActiveUpdate,
        WorkloadStoredSecretBindOutcome.ValidationRefused => StoredSecretBindOutcomes.ValidationRefused,
        WorkloadStoredSecretBindOutcome.HostRefused => StoredSecretBindOutcomes.HostRefused,
        WorkloadStoredSecretBindOutcome.Unresolved => StoredSecretBindOutcomes.Unresolved,
        WorkloadStoredSecretBindOutcome.PolicyRefused => StoredSecretBindOutcomes.PolicyRefused,
        WorkloadStoredSecretBindOutcome.Unreadable => StoredSecretBindOutcomes.Unreadable,
        WorkloadStoredSecretBindOutcome.NotStoredValue => StoredSecretBindOutcomes.NotStoredValue,
        _ => throw new InvalidOperationException($"Unknown workload secret bind outcome: {outcome}."),
    };

    private static string PluginBindFailureOutcome(SecretProviderFailureKind kind) =>
        kind is SecretProviderFailureKind.InvalidReference or SecretProviderFailureKind.Forbidden or SecretProviderFailureKind.UnknownProvider
            ? StoredSecretBindOutcomes.PolicyRefused : StoredSecretBindOutcomes.Unresolved;
}
