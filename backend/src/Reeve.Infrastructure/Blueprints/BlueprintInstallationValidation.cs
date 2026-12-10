using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintInstallationValidation(
    ReeveDbContext db,
    BlueprintCacheBlobs blobs,
    BlueprintBindingCheck bindingCheck,
    IAuditWriter auditWriter,
    ILogger logger)
{
    public async Task<IReadOnlyCollection<BindingValidationError>> GetBindingErrorsAsync(
        Guid userId, Guid homeId, Guid installationId, CancellationToken cancellationToken)
    {
        var installation = await db.BlueprintInstallations
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        if (installation.Status != BlueprintInstallationStatus.BindingError)
            return [];

        var entry = await FindEntryAsync(installation, cancellationToken);

        if (entry == null)
            return [new BindingValidationError("*", "blueprint.missing")];

        var contentJsonForValidation = await blobs.ReadAsync(entry.ContentKey, cancellationToken) ?? "{}";
        var inputDefinitions = BlueprintBindings.ParseInputDefinitions(installation.BlueprintId, contentJsonForValidation);
        var bindings = BlueprintBindings.ReadStored(installation.InputBindingsJson);

        var validationResult = await bindingCheck.CheckAsync(
            installation.BlueprintId, inputDefinitions, bindings, homeId, cancellationToken);
        return validationResult.Errors;
    }

    public async Task ValidateAllAsync(Guid userId, Guid homeId, CancellationToken cancellationToken)
    {
        var installations = await db.BlueprintInstallations
            .Where(i => i.Status == BlueprintInstallationStatus.Active)
            .ToListAsync(cancellationToken);

        var workflowIdsToDisable = new List<Guid>();

        var pendingAuditEntries = new List<AuditEntry>();

        foreach (var installation in installations)
        {
            var validationResult = await CheckInstallationAsync(installation, homeId, cancellationToken);
            if (validationResult is null || validationResult.IsValid)
                continue;

            var switchOff = WorkflowEnabledPolicy.Resolve(
                await WorkflowEnabledPolicy.FindAsync(db, installation.WorkflowId, cancellationToken));
            installation.MarkBindingError(switchOff);
            if (switchOff)
                workflowIdsToDisable.Add(installation.WorkflowId);

            pendingAuditEntries.Add(BindingErrorDetected(userId, installation, validationResult));
        }

        foreach (var workflowId in workflowIdsToDisable)
            await BlueprintWorkflowSwitch.SetEnabledAsync(db, workflowId, false, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        foreach (var pendingEntry in pendingAuditEntries)
        {
            await auditWriter.WriteAsync(pendingEntry, cancellationToken);
        }
    }

    private Task<BlueprintCacheEntry?> FindEntryAsync(BlueprintInstallation installation, CancellationToken cancellationToken) =>
        db.BlueprintCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == installation.RepositoryId && e.BlueprintId == installation.BlueprintId, cancellationToken);

    private async Task<BindingValidationResult?> CheckInstallationAsync(
        BlueprintInstallation installation, Guid homeId, CancellationToken cancellationToken)
    {
        var entry = await FindEntryAsync(installation, cancellationToken);

        if (entry == null)
            return null;

        IReadOnlyList<BlueprintInputDefinition> inputDefinitions;
        try
        {
            var validateContentJson = await blobs.ReadAsync(entry.ContentKey, cancellationToken) ?? "{}";
            inputDefinitions = BlueprintBindings.ParseInputDefinitions(installation.BlueprintId, validateContentJson);
        }
        catch (InvalidBlueprintInputSchemaException ex)
        {
            logger.LogWarning(ex, "Skipping the binding check of blueprint installation {InstallationId}: its cached content has an invalid input schema.", installation.Id);
            return null;
        }

        if (inputDefinitions.Count == 0)
            return null;

        var bindings = BlueprintBindings.ReadStored(installation.InputBindingsJson);

        return await bindingCheck.CheckAsync(installation.BlueprintId, inputDefinitions, bindings, homeId, cancellationToken);
    }

    private static AuditEntry BindingErrorDetected(
        Guid userId, BlueprintInstallation installation, BindingValidationResult validationResult)
    {
        var firstError = validationResult.Errors.Count > 0 ? validationResult.Errors[0] : default;
        return new AuditEntry(userId, "blueprint.installation.binding-error-detected",
            BlueprintInstaller.InstallationAuditEntity, installation.Id,
            new
            {
                installation.BlueprintId,
                offendingInput = firstError?.InputName,
                errorCode = firstError?.ErrorCode
            });
    }
}
