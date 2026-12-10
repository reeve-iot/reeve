using Reeve.Application.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.ObjectStorage;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;

using ReeveWorkflow.Abstractions;
namespace Reeve.Infrastructure.Blueprints;

internal enum BlueprintStagingSyncOutcome
{
    Unchanged,

    Changed,
}

internal readonly record struct BlueprintStagingSyncResult(
    BlueprintStagingSyncOutcome Outcome,
    string? ResolvedSha);

internal sealed class BlueprintRepositoryService(
    ReeveDbContext db,
    ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext workflowDb,
    IDeviceModelRevalidator modelRevalidator,
    ReeveWorkflow.Editor.IWorkflowEditorTransaction workflowTransaction,
    WorkflowService workflowService,
    WorkflowDraftPublisher draftPublisher,
    ReeveWorkflow.Core.Compilation.WorkflowCompilationService compiler,
    ReeveWorkflow.Core.Hosting.IWorkflowDefinitionSecrets workflowSecrets,
    IAuditWriter auditWriter,
    ISystemClock clock,
    IHttpClientFactory httpClientFactory,
    BlueprintBindingValidator bindingValidator,
    IOptions<BlueprintsOptions> options,
    IObjectStorageProvider objectStorageProvider,
    IAuthorizationService authorizationService,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    SsrfGuard ssrfGuard,
    IBlockedEgressRecorder blockedEgressRecorder,
    IServiceScopeFactory scopeFactory,
    IChangeLog changeLog,
    IFeatureConfig<IndexesConfig> indexesConfig,
    Reeve.Application.Configuration.IDeploymentCapabilities capabilities,
    Reeve.Infrastructure.Automations.WorkflowBlockRegistry blockRegistry,
    Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider syncLocks,
    IOptions<BlueprintMarketplaceOptions> marketplaceOptions,
    Microsoft.Extensions.Logging.ILogger<BlueprintRepositoryService> logger) : IBlueprintRepositoryService
{
    private const string GitHubHost = "github.com";
    private const string InstallationAuditEntity = "BlueprintInstallation";
    private const string RepositoryAuditEntity = "BlueprintRepository";
    private const string PathPlaceholder = "{path}";
    private const string BranchPlaceholder = "{branch}";

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private int MaxManifestSizeBytes => options.Value.EffectiveMaxManifestSizeBytes;

    private IObjectStorage MarketplaceStorage => objectStorageProvider.ForCore("blueprint-marketplace");

    private IObjectStorage BlueprintCacheStorage => objectStorageProvider.ForCore("blueprint-cache");


    public async Task<BlueprintRepositoryDto> AddRepositoryAsync(Guid userId, AddBlueprintRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Adding a blueprint repository is refused.");
        if (request.CredentialId is not null
            && !Reeve.Infrastructure.Repositories.RepositoryAuthorization.CredentialCanBeScopedTo(request.Url))
            throw new InvalidBlueprintRepositoryUrlException(
                request.Url,
                Reeve.Infrastructure.Repositories.RepositoryAuthorization.UnscopedCredentialReason,
                Reeve.Infrastructure.Repositories.RepositoryAuthorization.UnscopedCredentialDetail);

        ValidateRepositoryUrl(request.Url, request.RawUrlTemplate);

        try { ssrfGuard.ValidateUrl(request.Url); }
        catch (SsrfBlockedException ex)
        {
            RecordBoundaryEgressBlock(ex, request.Url, userId);
            throw new InvalidBlueprintRepositoryUrlException(request.Url);
        }

        if (string.IsNullOrWhiteSpace(request.RawUrlTemplate))
        {
            if (!hostPolicy.IsAllowed(request.Url))
                throw new InvalidBlueprintRepositoryUrlException(request.Url);
        }
        else
        {
            var resolvedTemplate = request.RawUrlTemplate
                .Replace(BranchPlaceholder, "main", StringComparison.Ordinal)
                .Replace(PathPlaceholder, "reeve-blueprints.json", StringComparison.Ordinal);
            try { ssrfGuard.ValidateUrl(resolvedTemplate); }
            catch (SsrfBlockedException ex)
            {
                RecordBoundaryEgressBlock(ex, resolvedTemplate, userId);
                throw new InvalidBlueprintRepositoryUrlException(request.RawUrlTemplate);
            }
            if (!hostPolicy.IsAllowed(resolvedTemplate))
                throw new InvalidBlueprintRepositoryUrlException(request.RawUrlTemplate);
        }

        if (!Enum.TryParse<BlueprintTrustLevel>(request.TrustLevel, ignoreCase: true, out var trustLevel))
            trustLevel = BlueprintTrustLevel.Community;

        if (request.CredentialId is Guid credentialId
            && !await Reeve.Infrastructure.Repositories.RepositoryAuthorization.CredentialIsAssignableAsync(db, credentialId, cancellationToken))
            throw new InvalidBlueprintRepositoryUrlException(
                request.Url,
                Reeve.Infrastructure.Repositories.RepositoryAuthorization.UnassignableCredentialReason,
                Reeve.Infrastructure.Repositories.RepositoryAuthorization.UnassignableCredentialDetail);

        var repo = new BlueprintRepository(
            Guid.NewGuid(), request.Name, request.Url,
            string.IsNullOrWhiteSpace(request.Branch) ? "main" : request.Branch,
            "/", request.RawUrlTemplate,
            true, trustLevel, userId, clock.UtcNow,
            credentialId: request.CredentialId);

        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.created", RepositoryAuditEntity, repo.Id, new { repo.Name }), cancellationToken);

        return MapToDto(repo);
    }

    public async Task<IReadOnlyCollection<BlueprintRepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default)
    {
        var repos = await db.BlueprintRepositories
            .AsNoTracking()
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken);

        return repos.Select(MapToDto).ToArray();
    }

    public async Task DeleteRepositoryAsync(Guid userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        var repo = await db.BlueprintRepositories
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Removing a blueprint repository is refused.");
        indexesConfig.EnsureNotOwnedByDeclared(repo.OwnerIndexId);

        var metadata = new { repo.Id, repo.Name, repo.Url, repo.Branch };
        var snapshotKeys = await BlueprintRepositoryRemoval.StageAsync(db, repo, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.deleted", RepositoryAuditEntity, repo.Id, metadata), cancellationToken);
        await BlueprintRepositoryRemoval.DeleteSnapshotsAsync(objectStorageProvider, snapshotKeys, logger);
    }

    public async Task<BlueprintRepositoryDto> UpdateRepositoryAsync(Guid userId, Guid repoId, UpdateBlueprintRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Editing a blueprint repository is refused.");
        var repo = await db.BlueprintRepositories
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        indexesConfig.EnsureNotOwnedByAnyIndex(repo.OwnerIndexId);

        ValidateRepositoryUrl(repo.Url, request.RawUrlTemplate ?? repo.RawUrlTemplate);

        repo.UpdateSettings(request.Name, request.Branch, request.Path, request.RawUrlTemplate, request.Enabled);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.updated", RepositoryAuditEntity, repo.Id, new { repo.Name, repo.Url, repo.Branch, repo.Enabled }), cancellationToken);

        return MapToDto(repo);
    }

    public async Task SyncRepositoryAsync(Guid? userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        var repo = await db.BlueprintRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Syncing a blueprint repository is refused.");

        try
        {
            await SyncRepositoryStagedAsync(repo.Id, fetchWhenRevisionUnknown: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not BlueprintRepositorySyncInProgressException and not BlueprintRepositoryNotFoundException)
        {
            if (!await RecordSyncFailureAsync(repo.Id, ex, cancellationToken))
                throw new BlueprintRepositoryNotFoundException(repo.Id);
            await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint_repository.synced", RepositoryAuditEntity, repo.Id, new { repo.Name, LastSyncStatus = BlueprintSyncStatus.Error, repo.LastCommitSha, LastSyncError = ex.Message }), cancellationToken);
            throw;
        }
    }

    internal static string SyncLockKey(Guid repositoryId) => $"blueprint-repository-sync:{repositoryId:N}";

    internal async Task SyncRepositoryStagedAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        await using var syncLock = await syncLocks.TryAcquireAsync(SyncLockKey(repositoryId), cancellationToken)
            ?? throw new BlueprintRepositorySyncInProgressException(repositoryId);
        using var heldLock = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, syncLock.Lost);
        await using var unitOfWork = scopeFactory.CreateAsyncScope();
        var unit = unitOfWork.ServiceProvider.GetRequiredService<BlueprintRepositoryService>();
        try
        {
            await unit.SyncRepositoryUnderLockAsync(repositoryId, fetchWhenRevisionUnknown, heldLock.Token);
        }
        catch (OperationCanceledException) when (syncLock.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BlueprintRepositorySyncInProgressException(repositoryId);
        }
    }

    private async Task SyncRepositoryUnderLockAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        var repo = await db.BlueprintRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new BlueprintRepositoryNotFoundException(repositoryId);
        var staleStaging = await db.BlueprintRepositoryReleasesStagings
            .Where(s => s.RepositoryId == repo.Id)
            .ToListAsync(cancellationToken);
        if (staleStaging.Count > 0)
        {
            foreach (var stale in staleStaging)
            {
                await BlueprintCacheStorage.DeleteAsync(stale.StagingManifestKey, cancellationToken);
                await BlueprintCacheStorage.DeleteAsync(stale.StagingContentKey, cancellationToken);
            }
            db.BlueprintRepositoryReleasesStagings.RemoveRange(staleStaging);
            await db.SaveChangesAsync(cancellationToken);
        }

        using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await SyncRepositoryToStagingAsync(db, repo, fetchWhenRevisionUnknown, cancellationToken);

            if (result.Outcome == BlueprintStagingSyncOutcome.Unchanged)
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            var liveEntries = await db.BlueprintCacheEntries
                .Where(e => e.RepositoryId == repo.Id)
                .ToListAsync(cancellationToken);

            var oldBlueprintIds = liveEntries.Select(e => e.BlueprintId).ToHashSet(StringComparer.Ordinal);

            db.BlueprintCacheEntries.RemoveRange(liveEntries);

            var stagingRows = db.BlueprintRepositoryReleasesStagings.Local
                .Where(s => s.RepositoryId == repo.Id)
                .ToList();

            var newLiveEntries = new List<BlueprintCacheEntry>();
            foreach (var staging in stagingRows)
            {
                var liveEntry = new BlueprintCacheEntry(
                    Guid.NewGuid(),
                    staging.RepositoryId,
                    staging.BlueprintId,
                    staging.Version,
                    staging.Checksum,
                    staging.IsTampered,
                    staging.FetchedUtc);
                db.BlueprintCacheEntries.Add(liveEntry);
                newLiveEntries.Add(liveEntry);
            }

            db.BlueprintRepositoryReleasesStagings.RemoveRange(stagingRows);

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            var newBlueprintIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < stagingRows.Count; i++)
            {
                var staging = stagingRows[i];
                var live = newLiveEntries[i];
                newBlueprintIds.Add(staging.BlueprintId);

                var manifestBytes = await BlueprintCacheStorage.GetBytesAsync(staging.StagingManifestKey, cancellationToken);
                var contentBytes = await BlueprintCacheStorage.GetBytesAsync(staging.StagingContentKey, cancellationToken);

                if (manifestBytes != null)
                    await BlueprintCacheStorage.PutBytesAsync(live.ManifestKey, manifestBytes, options: null, cancellationToken);
                if (contentBytes != null)
                    await BlueprintCacheStorage.PutBytesAsync(live.ContentKey, contentBytes, options: null, cancellationToken);

                await BlueprintCacheStorage.DeleteAsync(staging.StagingManifestKey, cancellationToken);
                await BlueprintCacheStorage.DeleteAsync(staging.StagingContentKey, cancellationToken);
            }

            foreach (var removedBlueprintId in oldBlueprintIds)
            {
                if (newBlueprintIds.Contains(removedBlueprintId))
                    continue;
                await BlueprintCacheStorage.DeleteAsync($"{repo.Id}/{removedBlueprintId}/manifest", cancellationToken);
                await BlueprintCacheStorage.DeleteAsync($"{repo.Id}/{removedBlueprintId}/content", cancellationToken);
            }

            repo.MarkSyncSuccess(result.ResolvedSha);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            try { await transaction.RollbackAsync(cancellationToken); } catch { }
            throw;
        }
    }

    internal async Task<bool> RecordSyncFailureAsync(Guid repositoryId, Exception failure, CancellationToken cancellationToken)
    {
        await using var unitOfWork = scopeFactory.CreateAsyncScope();
        var unit = unitOfWork.ServiceProvider.GetRequiredService<BlueprintRepositoryService>();
        return await unit.RecordSyncFailureInUnitAsync(repositoryId, failure.Message, cancellationToken);
    }

    private async Task<bool> RecordSyncFailureInUnitAsync(Guid repositoryId, string error, CancellationToken cancellationToken)
    {
        var repo = await db.BlueprintRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null)
            return false;
        repo.MarkSyncError(error);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (DatabaseContention.IsLostOptimisticRace(ex))
        {
            return false;
        }
    }

    public async Task<IReadOnlyCollection<BlueprintSummaryDto>> ListBlueprintsAsync(
        string? tag, Guid? repoId, string? trust, string? search,
        Guid? currentUserId, CancellationToken cancellationToken = default)
    {
        var query = db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .Where(e => e.Repository.Enabled)
            .AsQueryable();

        if (repoId.HasValue)
            query = query.Where(e => e.RepositoryId == repoId.Value);

        if (!string.IsNullOrWhiteSpace(trust) && Enum.TryParse<BlueprintTrustLevel>(trust, ignoreCase: true, out var trustLevel))
            query = query.Where(e => e.Repository.TrustLevel == trustLevel);

        var entries = await query.ToListAsync(cancellationToken);

        var installationsQuery = db.BlueprintInstallations
            .AsNoTracking()
            .AsQueryable();

        if (currentUserId.HasValue)
            installationsQuery = installationsQuery.Where(i => i.InstalledByUserId == currentUserId.Value);

        var installations = await installationsQuery.ToListAsync(cancellationToken);

        var installationMap = installations
            .GroupBy(i => (i.RepositoryId, i.BlueprintId))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.InstalledUtc).First());

        var result = new List<BlueprintSummaryDto>();
        foreach (var entry in entries)
        {
            var manifestJson = await ReadBlueprintBlobAsync(entry.ManifestKey, cancellationToken);
            if (manifestJson == null)
                continue;

            BlueprintManifestEntry? manifestEntry = null;
            try
            {
                manifestEntry = JsonSerializer.Deserialize<BlueprintManifestEntry>(manifestJson,
                    CaseInsensitiveJson);
            }
            catch
            {
                continue;
            }

            if (manifestEntry == null)
                continue;

            if (!string.IsNullOrWhiteSpace(tag) && (manifestEntry.Tags == null || !manifestEntry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
                continue;

            if (!string.IsNullOrWhiteSpace(search))
            {
                var searchLower = search;
                if (!manifestEntry.Name.Contains(searchLower, StringComparison.OrdinalIgnoreCase) &&
                    !(manifestEntry.Description?.Contains(searchLower, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;
            }

            installationMap.TryGetValue((entry.RepositoryId, entry.BlueprintId), out var installation);
            var updateAvailable = installation != null && installation.InstalledVersion != entry.Version;

            result.Add(new BlueprintSummaryDto(
                entry.BlueprintId,
                entry.RepositoryId,
                entry.Repository.Name,
                entry.Repository.TrustLevel.ToString(),
                manifestEntry.Name,
                entry.Version,
                manifestEntry.Tags ?? [],
                manifestEntry.Author,
                manifestEntry.Description,
                entry.IsTampered,
                installation?.InstalledVersion,
                updateAvailable));
        }

        return result;
    }

    public async Task<BlueprintDetailsDto> GetBlueprintDetailsAsync(Guid repoId, string blueprintId, Guid? currentUserId, CancellationToken cancellationToken = default)
    {
        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId, cancellationToken)
            ?? throw new BlueprintNotFoundException(blueprintId);

        var manifestJson = await ReadBlueprintBlobAsync(entry.ManifestKey, cancellationToken);
        var contentJson = await ReadBlueprintBlobAsync(entry.ContentKey, cancellationToken);

        BlueprintManifestEntry? manifestEntry = null;
        if (manifestJson != null)
        {
            try
            {
                manifestEntry = JsonSerializer.Deserialize<BlueprintManifestEntry>(manifestJson,
                    CaseInsensitiveJson);
            }
            catch { }
        }

        if (manifestEntry == null)
            throw new BlueprintNotFoundException(blueprintId);

        var installation = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == blueprintId)
            .Where(i => !currentUserId.HasValue || i.InstalledByUserId == currentUserId.Value)
            .OrderByDescending(i => i.InstalledUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var updateAvailable = installation != null && installation.InstalledVersion != entry.Version;

        var (hasCSharp, scriptNodeIds) = DetectCSharpScriptNodes(contentJson ?? "{}");

        string? inputsSchemaJson = null;
        if (contentJson != null)
        {
            try
            {
                using var contentDoc = JsonDocument.Parse(contentJson);
                if (contentDoc.RootElement.TryGetProperty("inputs", out var inputsEl))
                    inputsSchemaJson = inputsEl.GetRawText();
            }
            catch { }
        }

        return new BlueprintDetailsDto(
            entry.BlueprintId,
            entry.RepositoryId,
            entry.Repository.Name,
            entry.Repository.TrustLevel.ToString(),
            manifestEntry.Name,
            entry.Version,
            manifestEntry.Tags ?? [],
            manifestEntry.MinPlatformVersion,
            manifestEntry.Author,
            manifestEntry.Description,
            entry.IsTampered,
            installation?.InstalledVersion,
            updateAvailable,
            contentJson ?? "{}",
            hasCSharp,
            scriptNodeIds,
            inputsSchemaJson);
    }

    public async Task<InstallBlueprintResponse> InstallBlueprintAsync(
        Guid userId, Guid homeId, Guid repoId, string blueprintId,
        InstallBlueprintWithInputsRequest request, bool approveScripts,
        CancellationToken cancellationToken = default)
    {
        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId, cancellationToken)
            ?? throw new BlueprintNotFoundException(blueprintId);

        var (contentJson, exportDto, hasCSharp, scriptNodeIds) = await GateEntryAsync(
            userId, entry, approveScripts || request.ApproveScripts, "blueprint-install", cancellationToken);

        var inputDefinitions = ParseInputDefinitions(blueprintId, contentJson);

        var bindings = BlueprintDefaultBindings.Apply(request.InputBindings, inputDefinitions);
        if (inputDefinitions.Count > 0 && homeId != Guid.Empty)
        {
            var validationResult = await bindingValidator.ValidateAsync(
                blueprintId, inputDefinitions, bindings, homeId, cancellationToken);
            if (!validationResult.IsValid)
                throw new BlueprintInputBindingValidationException(blueprintId, validationResult.Errors);
        }
        else if (inputDefinitions.Count > 0)
        {
            ValidateBindingSchemaOnly(blueprintId, inputDefinitions, bindings);
        }

        var workflowJson = exportDto.DefinitionJson ?? "{}";
        var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);
        var resolvedJson = inputDefinitions.Count > 0
            ? BlueprintPlaceholderResolver.Resolve(remappedJson, bindings, inputDefinitions)
            : remappedJson;

        scriptNodeIds = await GateResolvedAsync(
            userId, entry, resolvedJson, approveScripts || request.ApproveScripts, "blueprint-install", cancellationToken);
        hasCSharp = scriptNodeIds.Count > 0;

        var resolvedExport = exportDto with
        {
            Name = string.IsNullOrWhiteSpace(request.NewName) ? exportDto.Name : request.NewName,
            DefinitionJson = resolvedJson,
        };

        var (identityDeviceMapping, identityRoomMapping) = BuildLocalReferenceMappings(inputDefinitions, bindings);

        var importRequest = new WorkflowImportRequest(
            resolvedExport,
            resolvedExport.Name,
            request.FolderId,
            DeviceIdMapping: identityDeviceMapping,
            RoomIdMapping: identityRoomMapping);

        var manifestJson = await ReadBlueprintBlobAsync(entry.ManifestKey, cancellationToken);
        BlueprintManifestEntry? manifestEntry = null;
        if (manifestJson != null)
        {
            try
            {
                manifestEntry = JsonSerializer.Deserialize<BlueprintManifestEntry>(manifestJson,
                    CaseInsensitiveJson);
            }
            catch { }
        }

        var inputBindingsJson = JsonSerializer.Serialize(bindings);

        WorkflowResponse workflow;
        IReadOnlyList<DroppedWorkflowSecretResponse> droppedSecrets;
        BlueprintInstallation installation;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var handover = ConfigWrite.Adopt(transaction);
            try
            {
                var imported = await workflowService.ImportWorkflowAsync(userId, importRequest, cancellationToken);
                workflow = imported.Workflow;
                droppedSecrets = imported.DroppedSecrets;

                installation = new BlueprintInstallation(
                    Guid.NewGuid(), workflow.Id, repoId, blueprintId,
                    manifestEntry?.Version ?? entry.Version, null,
                    clock.UtcNow, userId,
                    inputBindingsJson: inputBindingsJson,
                    status: BlueprintInstallationStatus.Active);

                db.BlueprintInstallations.Add(installation);
                await db.SaveChangesAsync(cancellationToken);

                await handover.AppendAsync(changeLog, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        var published = (await draftPublisher.PublishAsync(userId, [workflow.Id]))[0];

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.created", InstallationAuditEntity, installation.Id,
                new { blueprintId, repoId, version = installation.InstalledVersion }),
            CancellationToken.None);
        return new InstallBlueprintResponse(workflow.Id, workflow.Name, hasCSharp, scriptNodeIds,
            published.Outcome, published.VersionId, published.VersionNumber, published.Diagnostics)
        {
            DroppedSecrets = droppedSecrets,
        };
    }

    public async Task<BlueprintInstallationDto> GetInstallationAsync(
        Guid userId, Guid installationId, CancellationToken cancellationToken = default)
    {
        var installation = await db.BlueprintInstallations
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        return MapInstallationToDto(installation);
    }

    public async Task<IReadOnlyCollection<BlueprintInstallationDto>> GetInstallationsAsync(
        Guid userId, CancellationToken cancellationToken = default)
    {
        var installations = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);

        return installations.Select(MapInstallationToDto).ToArray();
    }

    public async Task<UpdateBlueprintResult> UpdateInstallationAsync(
        Guid userId, Guid homeId, Guid installationId, bool approveScripts = false, bool discardDraft = false,
        CancellationToken cancellationToken = default)
    {
        var installation = await db.BlueprintInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == installation.RepositoryId && e.BlueprintId == installation.BlueprintId, cancellationToken)
            ?? throw new BlueprintNotFoundException(installation.BlueprintId);

        var (contentJson, exportDto, _, _) = await GateEntryAsync(
            userId, entry, approveScripts, "blueprint-update", cancellationToken);

        var newInputDefinitions = ParseInputDefinitions(installation.BlueprintId, contentJson);
        var existingBindings = BuildBindingsDictionary(
            JsonSerializer.Deserialize<Dictionary<string, object?>>(installation.InputBindingsJson,
                CaseInsensitiveJson));

        var missingInputs = newInputDefinitions
            .Where(d => d.Required && d.Default == null && !existingBindings.ContainsKey(d.Name))
            .Select(d => d.Name)
            .ToList();

        if (missingInputs.Count > 0)
        {
            return new UpdateBlueprintResult(
                RequiresNewBindings: true,
                MissingInputNames: missingInputs,
                UpdatedInstallation: null);
        }

        var (retainedBindings, droppedInputs) = RetainDeclaredBindings(existingBindings, newInputDefinitions);
        var updatedBindings = BlueprintDefaultBindings.Apply(retainedBindings, newInputDefinitions);

        if (newInputDefinitions.Count > 0 && homeId != Guid.Empty)
        {
            var validationResult = await bindingValidator.ValidateAsync(
                installation.BlueprintId, newInputDefinitions, updatedBindings, homeId, cancellationToken);
            if (!validationResult.IsValid)
                throw new BlueprintInputBindingValidationException(installation.BlueprintId, validationResult.Errors);
        }

        var workflowJson = exportDto.DefinitionJson ?? "{}";
        var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);
        var resolvedJson = newInputDefinitions.Count > 0
            ? BlueprintPlaceholderResolver.Resolve(remappedJson, updatedBindings, newInputDefinitions)
            : remappedJson;

        var resolvedExport = exportDto with
        {
            Name = await WorkflowNameOrNullAsync(installation.WorkflowId, cancellationToken)
                .ConfigureAwait(false) ?? exportDto.Name,
            DefinitionJson = resolvedJson,
        };
        resolvedExport = await MigrateRerenderAsync(resolvedExport, cancellationToken).ConfigureAwait(false);
        await GateResolvedAsync(
            userId, entry, resolvedExport.DefinitionJson, approveScripts, "blueprint-update", cancellationToken);

        IReadOnlyCollection<Guid> devicesBefore = [];
        ReeveWorkflow.Core.Hosting.WorkflowSecretAdmission? rerendered = null;
        BlueprintInstall? historyRow = null;
        string updatedBindingsJson;
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var handover = ConfigWrite.Adopt(tx);
        try
        {
            await using (var workflowScope = await workflowTransaction.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                var workflow = await BumpAndLoadAsync(installation.WorkflowId, cancellationToken);

                if (workflow != null && installation.WorkflowSwitchedOffByBindingError)
                    await SetWorkflowEnabledAsync(workflow.Id, true, cancellationToken);

                if (workflow != null)
                {
                    var unchanged = IsUnchangedRerender(workflow, resolvedExport);
                    if (!unchanged)
                    {
                        devicesBefore = await modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", installation.WorkflowId, cancellationToken);
                        rerendered = await PersistRerenderedDefinitionAsync(userId, workflow, resolvedExport, discardDraft, cancellationToken);
                    }
                    await workflowDb.SaveChangesAsync(cancellationToken);
                }

                await workflowScope.CommitAsync(cancellationToken);
            }

            updatedBindingsJson = JsonSerializer.Serialize(updatedBindings);
            historyRow = BlueprintInstallHistory.StageVersionMove(db, clock, installation, installation.InstalledVersion, entry.Version);
            installation.UpdateBindings(updatedBindingsJson, entry.Version);
            await db.SaveChangesAsync(cancellationToken);
            await WriteHistorySnapshotAsync(historyRow, contentJson, updatedBindingsJson, cancellationToken);
            await handover.AppendAsync(changeLog, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }

        if (rerendered is not null)
        {
            await WorkflowPublishModelRescanner.RescanAsync(db, modelRevalidator, installation.WorkflowId, devicesBefore, CancellationToken.None);
            await WorkflowSecretBindingAudit.WriteAsync(
                auditWriter, userId, installation.WorkflowId, rerendered.BoundReferences, rerendered.DroppedReferences, cancellationToken);
        }

        var auditMeta = droppedInputs.Count > 0
            ? (object)new { installation.BlueprintId, version = entry.Version, droppedInputs }
            : new { installation.BlueprintId, version = entry.Version };

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.updated", InstallationAuditEntity, installation.Id, auditMeta),
            cancellationToken);

        await PruneHistoryAsync(historyRow, installation);

        return new UpdateBlueprintResult(
            RequiresNewBindings: false,
            MissingInputNames: [],
            UpdatedInstallation: MapInstallationToDto(installation));
    }

    public async Task<IReadOnlyCollection<BindingValidationError>> GetBindingErrorsAsync(
        Guid userId, Guid homeId, Guid installationId, CancellationToken cancellationToken = default)
    {
        var installation = await db.BlueprintInstallations
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        if (installation.Status != BlueprintInstallationStatus.BindingError)
            return [];

        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == installation.RepositoryId && e.BlueprintId == installation.BlueprintId, cancellationToken);

        if (entry == null)
            return [new BindingValidationError("*", "blueprint.missing")];

        var contentJsonForValidation = await ReadBlueprintBlobAsync(entry.ContentKey, cancellationToken) ?? "{}";
        var inputDefinitions = ParseInputDefinitions(installation.BlueprintId, contentJsonForValidation);
        var bindings = BuildBindingsDictionary(
            JsonSerializer.Deserialize<Dictionary<string, object?>>(installation.InputBindingsJson,
                CaseInsensitiveJson));

        BindingValidationResult validationResult;
        if (homeId != Guid.Empty)
        {
            validationResult = await bindingValidator.ValidateAsync(
                installation.BlueprintId, inputDefinitions, bindings, homeId, cancellationToken);
        }
        else
        {
            var errors = new List<BindingValidationError>();
            foreach (var inputDef in inputDefinitions)
            {
                bindings.TryGetValue(inputDef.Name, out var val);
                var err = BlueprintInputSchemaValidator.ValidateBindingValue(inputDef, val);
                if (err != null) errors.Add(new BindingValidationError(inputDef.Name, err));
            }
            validationResult = new BindingValidationResult(errors.Count == 0, errors);
        }
        return validationResult.Errors;
    }

    public async Task<BlueprintInstallationDto> RepairInstallationAsync(
        Guid userId, Guid homeId, Guid installationId,
        RepairInstallationRequest request, bool approveScripts = false, bool discardDraft = false,
        CancellationToken cancellationToken = default)
    {
        var installation = await db.BlueprintInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == installation.RepositoryId && e.BlueprintId == installation.BlueprintId, cancellationToken)
            ?? throw new BlueprintNotFoundException(installation.BlueprintId);

        var (repairContentJson, exportDto, _, _) = await GateEntryAsync(
            userId, entry, approveScripts, "blueprint-repair", cancellationToken);
        var inputDefinitions = ParseInputDefinitions(installation.BlueprintId, repairContentJson);
        var (retainedBindings, droppedInputs) = RetainDeclaredBindings(
            BuildBindingsDictionary(request.InputBindings), inputDefinitions);
        var newBindings = BlueprintDefaultBindings.Apply(retainedBindings, inputDefinitions);

        if (homeId != Guid.Empty)
        {
            var validationResult = await bindingValidator.ValidateAsync(
                installation.BlueprintId, inputDefinitions, newBindings, homeId, cancellationToken);
            if (!validationResult.IsValid)
                throw new BlueprintInputBindingValidationException(installation.BlueprintId, validationResult.Errors);
        }
        else
        {
            ValidateBindingSchemaOnly(installation.BlueprintId, inputDefinitions, newBindings);
        }

        var workflowJson = exportDto.DefinitionJson ?? "{}";
        var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);
        var resolvedJson = inputDefinitions.Count > 0
            ? BlueprintPlaceholderResolver.Resolve(remappedJson, newBindings, inputDefinitions)
            : remappedJson;

        var resolvedExport = exportDto with
        {
            Name = await WorkflowNameOrNullAsync(installation.WorkflowId, cancellationToken)
                .ConfigureAwait(false) ?? exportDto.Name,
            DefinitionJson = resolvedJson,
        };
        resolvedExport = await MigrateRerenderAsync(resolvedExport, cancellationToken).ConfigureAwait(false);
        await GateResolvedAsync(
            userId, entry, resolvedExport.DefinitionJson, approveScripts, "blueprint-repair", cancellationToken);

        var versionBefore = installation.InstalledVersion;
        BlueprintInstall? historyRow = null;
        string repairedBindingsJson;

        IReadOnlyCollection<Guid> devicesBefore = [];
        ReeveWorkflow.Core.Hosting.WorkflowSecretAdmission? rerendered = null;
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var handover = ConfigWrite.Adopt(tx);
        try
        {
            await using (var workflowScope = await workflowTransaction.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                var workflow = await BumpAndLoadAsync(installation.WorkflowId, cancellationToken);

                if (workflow != null)
                {
                    if (installation.WorkflowSwitchedOffByBindingError)
                        await SetWorkflowEnabledAsync(workflow.Id, true, cancellationToken);

                    var unchanged = IsUnchangedRerender(workflow, resolvedExport);
                    if (!unchanged)
                    {
                        devicesBefore = await modelRevalidator.ReadReferencedDeviceIdsAsync("workflow", installation.WorkflowId, cancellationToken);
                        rerendered = await PersistRerenderedDefinitionAsync(userId, workflow, resolvedExport, discardDraft, cancellationToken);
                    }
                    await workflowDb.SaveChangesAsync(cancellationToken);
                }

                await workflowScope.CommitAsync(cancellationToken);
            }

            repairedBindingsJson = JsonSerializer.Serialize(newBindings);
            historyRow = BlueprintInstallHistory.StageVersionMove(db, clock, installation, versionBefore, entry.Version);
            installation.UpdateBindings(repairedBindingsJson, entry.Version);
            await db.SaveChangesAsync(cancellationToken);
            await WriteHistorySnapshotAsync(historyRow, repairContentJson, repairedBindingsJson, cancellationToken);
            await handover.AppendAsync(changeLog, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }

        if (rerendered is not null)
        {
            await WorkflowPublishModelRescanner.RescanAsync(db, modelRevalidator, installation.WorkflowId, devicesBefore, CancellationToken.None);
            await WorkflowSecretBindingAudit.WriteAsync(
                auditWriter, userId, installation.WorkflowId, rerendered.BoundReferences, rerendered.DroppedReferences, cancellationToken);
        }

        await auditWriter.WriteAsync(
            new AuditEntry(userId, "blueprint.installation.repaired", InstallationAuditEntity, installation.Id,
                droppedInputs.Count > 0
                    ? (object)new { installation.BlueprintId, version = entry.Version, previousVersion = versionBefore, droppedInputs }
                    : new { installation.BlueprintId, version = entry.Version, previousVersion = versionBefore }),
            cancellationToken);

        await PruneHistoryAsync(historyRow, installation);

        return MapInstallationToDto(installation);
    }

    public async Task ValidateAllInstallationsAsync(
        Guid userId, Guid homeId, CancellationToken cancellationToken = default)
    {
        var installations = await db.BlueprintInstallations
            .Where(i => i.Status == BlueprintInstallationStatus.Active)
            .ToListAsync(cancellationToken);

        var workflowIdsToDisable = new List<Guid>();

        var pendingAuditEntries = new List<AuditEntry>();

        foreach (var installation in installations)
        {
            var entry = await db.BlueprintCacheEntries
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.RepositoryId == installation.RepositoryId && e.BlueprintId == installation.BlueprintId, cancellationToken);

            if (entry == null)
                continue;

            IReadOnlyList<BlueprintInputDefinition> inputDefinitions;
            try
            {
                var validateContentJson = await ReadBlueprintBlobAsync(entry.ContentKey, cancellationToken) ?? "{}";
                inputDefinitions = ParseInputDefinitions(installation.BlueprintId, validateContentJson);
            }
            catch (InvalidBlueprintInputSchemaException ex)
            {
                // There is no installation state for unreadable content, so the installation keeps its status.
                logger.LogWarning(ex, "Skipping the binding check of blueprint installation {InstallationId}: its cached content has an invalid input schema.", installation.Id);
                continue;
            }

            if (inputDefinitions.Count == 0) continue;

            var bindings = BuildBindingsDictionary(
                JsonSerializer.Deserialize<Dictionary<string, object?>>(installation.InputBindingsJson,
                    CaseInsensitiveJson));

            BindingValidationResult validationResult;
            if (homeId != Guid.Empty)
            {
                validationResult = await bindingValidator.ValidateAsync(
                    installation.BlueprintId, inputDefinitions, bindings, homeId, cancellationToken);
            }
            else
            {
                var errors = new List<BindingValidationError>();
                foreach (var inputDef in inputDefinitions)
                {
                    bindings.TryGetValue(inputDef.Name, out var val);
                    var err = BlueprintInputSchemaValidator.ValidateBindingValue(inputDef, val);
                    if (err != null) errors.Add(new BindingValidationError(inputDef.Name, err));
                }
                validationResult = new BindingValidationResult(errors.Count == 0, errors);
            }

            if (!validationResult.IsValid)
            {
                var switchOff = WorkflowEnabledPolicy.Resolve(
                    await WorkflowEnabledPolicy.FindAsync(db, installation.WorkflowId, cancellationToken));
                installation.MarkBindingError(switchOff);
                if (switchOff)
                    workflowIdsToDisable.Add(installation.WorkflowId);

                var firstError = validationResult.Errors.Count > 0 ? validationResult.Errors[0] : default;
                pendingAuditEntries.Add(
                    new AuditEntry(userId, "blueprint.installation.binding-error-detected",
                        InstallationAuditEntity, installation.Id,
                        new
                        {
                            installation.BlueprintId,
                            offendingInput = firstError?.InputName,
                            errorCode = firstError?.ErrorCode
                        }));
            }
        }

        if (workflowIdsToDisable.Count > 0)
        {
            foreach (var workflowId in workflowIdsToDisable)
                await SetWorkflowEnabledAsync(workflowId, false, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);

        foreach (var pendingEntry in pendingAuditEntries)
        {
            await auditWriter.WriteAsync(pendingEntry, cancellationToken);
        }
    }

    private async Task SetWorkflowEnabledAsync(Guid workflowId, bool enabled, CancellationToken cancellationToken)
    {
        var state = await db.WorkflowEnabledStates.FirstOrDefaultAsync(s => s.WorkflowId == workflowId, cancellationToken);
        if (state is null)
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, enabled));
        else
            state.SetEnabled(enabled);
    }

    private async Task<string?> WorkflowNameOrNullAsync(Guid workflowId, CancellationToken cancellationToken) =>
        await workflowDb.Workflows.AsNoTracking()
            .Where(w => w.Id == workflowId)
            .Select(w => w.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private async Task<Dictionary<Guid, string>> WorkflowNamesAsync(
        IEnumerable<Guid> workflowIds, CancellationToken cancellationToken)
    {
        var ids = workflowIds.Distinct().ToArray();
        return await workflowDb.Workflows.AsNoTracking()
            .Where(w => ids.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Name, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyCollection<UpdateAvailableDto>> CheckForUpdatesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var installations = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);

        var result = new List<UpdateAvailableDto>();

        var workflowNames = await WorkflowNamesAsync(
            installations.Select(i => i.WorkflowId), cancellationToken).ConfigureAwait(false);

        foreach (var installation in installations)
        {
            var latestEntry = await db.BlueprintCacheEntries
                .AsNoTracking()
                .Include(e => e.Repository)
                .Where(e => e.RepositoryId == installation.RepositoryId && e.BlueprintId == installation.BlueprintId)
                .FirstOrDefaultAsync(cancellationToken);

            if (latestEntry == null)
                continue;

            if (latestEntry.Version != installation.InstalledVersion)
            {
                result.Add(new UpdateAvailableDto(
                    installation.BlueprintId,
                    installation.RepositoryId,
                    latestEntry.Repository.Name,
                    installation.InstalledVersion,
                    latestEntry.Version,
                    installation.WorkflowId,
                    workflowNames.TryGetValue(installation.WorkflowId, out var name) ? name : string.Empty));
            }
        }

        return result;
    }

    public async Task UninstallBlueprintAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default)
    {
        var installation = await db.BlueprintInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId && i.InstalledByUserId == userId, cancellationToken)
            ?? throw new BlueprintInstallationNotFoundException(installationId);

        var metadata = new { installation.BlueprintId, installation.RepositoryId, installation.InstalledVersion, installation.WorkflowId };
        db.BlueprintInstallations.Remove(installation);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint.uninstalled", "Blueprint", installationId, metadata), cancellationToken);
    }

    private static IReadOnlyList<BlueprintInputDefinition> ParseInputDefinitions(string blueprintId, string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            return BlueprintInputSchemaValidator.ValidateAndParse(blueprintId, doc.RootElement);
        }
        catch (InvalidBlueprintInputSchemaException)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private async Task<GatedContent> GateEntryAsync(
        Guid userId, BlueprintCacheEntry entry, bool approveScripts, string operation,
        CancellationToken cancellationToken) =>
        await GateContentAsync(
            authorizationService, auditWriter, MaxManifestSizeBytes, userId, entry.BlueprintId,
            entry.Repository.TrustLevel, entry.IsTampered,
            entry.IsTampered ? null : await ReadBlueprintBlobAsync(entry.ContentKey, cancellationToken),
            approveScripts, operation, capabilities, blockRegistry, cancellationToken);

    internal sealed record GatedContent(
        string ContentJson, WorkflowExportDto Export, bool HasCSharp, IReadOnlyCollection<string> ScriptNodeIds);

    internal static async Task<GatedContent> GateContentAsync(
        IAuthorizationService authorization, IAuditWriter audit, int maxContentBytes, Guid userId, string blueprintId,
        BlueprintTrustLevel trustLevel, bool isTampered, string? contentJson, bool approveScripts, string operation,
        Reeve.Application.Configuration.IDeploymentCapabilities capabilities,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks, CancellationToken cancellationToken)
    {
        if (isTampered || contentJson is null)
            throw new BlueprintTamperedOrUnavailableException(blueprintId);

        if (contentJson.Length > maxContentBytes)
            throw new InvalidBlueprintManifestException($"blueprint '{blueprintId}' content exceeds the 2 MiB size limit");

        WorkflowExportDto? exportDto;
        try
        {
            exportDto = BlueprintContentExport.Read(contentJson, blueprintId);
        }
        catch (Exception ex) when (ex is not BlueprintContentMemberUnknownException)
        {
            throw new BlueprintTamperedOrUnavailableException(blueprintId);
        }

        if (exportDto == null)
            throw new BlueprintTamperedOrUnavailableException(blueprintId);

        var scriptNodeIds = await GateScriptsAsync(
            authorization, audit, userId, blueprintId, trustLevel, exportDto.DefinitionJson, approveScripts, operation,
            capabilities, blocks, cancellationToken);

        return new GatedContent(contentJson, exportDto, scriptNodeIds.Count > 0, scriptNodeIds);
    }

    private Task<IReadOnlyCollection<string>> GateResolvedAsync(
        Guid userId, BlueprintCacheEntry entry, string? resolvedDefinitionJson, bool approveScripts, string operation,
        CancellationToken cancellationToken) =>
        GateScriptsAsync(
            authorizationService, auditWriter, userId, entry.BlueprintId, entry.Repository.TrustLevel, resolvedDefinitionJson,
            approveScripts, operation, capabilities, blockRegistry, cancellationToken);

    internal static async Task<IReadOnlyCollection<string>> GateScriptsAsync(
        IAuthorizationService authorization, IAuditWriter audit, Guid userId, string blueprintId,
        BlueprintTrustLevel trustLevel, string? definitionJson, bool approveScripts, string operation,
        Reeve.Application.Configuration.IDeploymentCapabilities capabilities,
        Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks, CancellationToken cancellationToken)
    {
        if (!TryFindGatedNodes(definitionJson, blocks, out var gatedNodes))
            throw new InvalidBlueprintManifestException($"blueprint '{blueprintId}' holds a workflow definition that cannot be decoded");
        if (gatedNodes.Count == 0)
            return [];

        var permissions = await authorization.GetPermissionCodesAsync(userId, cancellationToken);
        if (!permissions.Contains(PermissionCodes.WorkflowsScripting, StringComparer.OrdinalIgnoreCase))
        {
            await audit.WriteAsync(new AuditEntry(
                ActorUserId: userId,
                Action: "workflow.scripting.denied",
                EntityType: "Blueprint",
                EntityId: null,
                Metadata: new { Reason = operation, BlueprintId = blueprintId }), cancellationToken);
            throw new WorkflowScriptingPermissionException();
        }

        if (!capabilities.IsOn(CapabilitySwitches.CSharpScripting)
            && gatedNodes.Any(node => WorkflowScriptingSwitch.IsScriptBlockId(node.BlockTypeId)))
            throw WorkflowScriptingSwitch.Refusal($"Blueprint '{blueprintId}' holds a C# script block and cannot be applied.");

        var nodeIds = gatedNodes.Select(node => node.NodeId).ToList();
        if (trustLevel == BlueprintTrustLevel.Community && !approveScripts)
            throw new BlueprintCSharpScriptApprovalRequiredException(nodeIds);

        return nodeIds;
    }

    private static (Dictionary<string, object?> Retained, List<string> Dropped) RetainDeclaredBindings(
        IReadOnlyDictionary<string, object?> bindings, IReadOnlyList<BlueprintInputDefinition> inputDefinitions)
    {
        var declared = new HashSet<string>(inputDefinitions.Select(d => d.Name));
        return (
            bindings.Where(kv => declared.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
            bindings.Keys.Where(k => !declared.Contains(k)).ToList());
    }

    private static Dictionary<string, object?> BuildBindingsDictionary(
        IReadOnlyDictionary<string, object?>? source)
    {
        if (source == null) return new Dictionary<string, object?>();
        return source.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private static Dictionary<string, object?> BuildBindingsDictionary(
        Dictionary<string, object?>? source)
    {
        if (source == null) return new Dictionary<string, object?>();
        return source.ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    private static void ValidateBindingSchemaOnly(
        string blueprintId,
        IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
        IReadOnlyDictionary<string, object?> bindings)
    {
        var errors = new List<BindingValidationError>();
        foreach (var inputDef in inputDefinitions)
        {
            bindings.TryGetValue(inputDef.Name, out var val);
            var err = BlueprintInputSchemaValidator.ValidateBindingValue(inputDef, val);
            if (err != null)
                errors.Add(new BindingValidationError(inputDef.Name, err));
        }
        if (errors.Count > 0)
            throw new BlueprintInputBindingValidationException(blueprintId, errors);
    }

    private static BlueprintInstallationDto MapInstallationToDto(BlueprintInstallation installation)
    {
        return new BlueprintInstallationDto(
            installation.Id,
            installation.WorkflowId,
            installation.RepositoryId,
            installation.BlueprintId,
            installation.InstalledVersion,
            installation.SourceVersion,
            installation.PinnedToVersion,
            installation.InstalledUtc,
            installation.InstalledByUserId,
            installation.InputBindingsJson,
            installation.Status.ToString());
    }

    private async Task<Workflow?> BumpAndLoadAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var bumped = await workflowDb.Workflows
            .Where(w => w.Id == workflowId)
            .ExecuteUpdateAsync(set => set.SetProperty(w => w.Revision, w => w.Revision + 1), cancellationToken);
        if (bumped == 0)
            return null;

        return await workflowDb.Workflows
            .Include(w => w.CurrentVersion)
            .FirstAsync(w => w.Id == workflowId, cancellationToken);
    }

    private async Task<ReeveWorkflow.Core.Hosting.WorkflowSecretAdmission> PersistRerenderedDefinitionAsync(
        Guid userId, Workflow workflow, WorkflowExportDto resolvedExport, bool discardDraft,
        CancellationToken cancellationToken)
    {
        if (workflow.DraftVersionId is not null && !discardDraft)
            throw new BlueprintWorkflowDraftWouldBeDiscardedException(workflow.Id);

        var now = clock.UtcNow;

        var nextVersionNumber = await workflowDb.WorkflowVersions
            .Where(v => v.WorkflowId == workflow.Id)
            .MaxAsync(v => (int?)v.VersionNumber, cancellationToken) ?? 0;
        nextVersionNumber++;

        var definitionJson = resolvedExport.DefinitionJson
            ?? throw new InvalidOperationException("A re-rendered blueprint export always carries the definition it rendered.");
        var admission = await AdmitRerenderAsync(userId, workflow, resolvedExport, definitionJson, cancellationToken);
        var newVersion = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, nextVersionNumber, admission.Definition,
            resolvedExport.InputParametersJson, resolvedExport.OutputParametersJson,
            userId, now, isPublished: true, publishedAtUtc: now);

        var verdict = await compiler.EnsureAsync(newVersion, null, cancellationToken);
        if (!verdict.IsValid)
            throw new WorkflowDoesNotCompileException(verdict.Diagnostics);

        workflowDb.WorkflowVersions.Add(newVersion);
        workflow.SetCurrentVersion(newVersion, now);
        workflow.SetDraftVersion(null, now);
        return admission;
    }

    private async Task<ReeveWorkflow.Core.Hosting.WorkflowSecretAdmission> AdmitRerenderAsync(
        Guid userId, Workflow workflow, WorkflowExportDto resolvedExport, string definitionJson, CancellationToken cancellationToken)
    {
        ReeveWorkflow.Editor.WorkflowDefinitionAdmission.EnsureReadable(
            definitionJson, resolvedExport.InputParametersJson, resolvedExport.OutputParametersJson);
        try
        {
            return await workflowSecrets.AdmitAsync(
                new ReeveWorkflow.Core.Hosting.WorkflowSecretSave(userId, workflow.Id, ReeveWorkflow.Core.Hosting.WorkflowDefinitionOrigin.Edited),
                workflow.CurrentVersion?.DefinitionJson, definitionJson, cancellationToken);
        }
        catch (ReeveWorkflow.Core.Hosting.WorkflowSecretSaveRefusedException refusal)
        {
            throw new WorkflowSaveRefusedException(refusal.Message, refusal.Code);
        }
    }

    private async Task<WorkflowExportDto> MigrateRerenderAsync(WorkflowExportDto export, CancellationToken cancellationToken)
    {
        var migrated = await workflowService.MigrateImportAsync(
            export.DefinitionJson, export.InputParametersJson, export.OutputParametersJson, null, null, cancellationToken)
            .ConfigureAwait(false);
        return export with
        {
            DefinitionJson = migrated.DefinitionJson,
            InputParametersJson = migrated.InputParametersJson,
            OutputParametersJson = migrated.OutputParametersJson,
        };
    }

    private static bool IsUnchangedRerender(Workflow workflow, WorkflowExportDto resolvedExport) =>
        workflow.CurrentVersion is { } current &&
        SameDefinitionJson(current.DefinitionJson, resolvedExport.DefinitionJson) &&
        SameDefinitionJson(current.InputParametersJson, resolvedExport.InputParametersJson) &&
        SameDefinitionJson(current.OutputParametersJson, resolvedExport.OutputParametersJson);

    internal static bool SameDefinitionJson(string? left, string? right)
    {
        if (left is null || right is null)
            return left == right;

        try
        {
            using var leftDocument = JsonDocument.Parse(left);
            using var rightDocument = JsonDocument.Parse(right);
            return JsonElement.DeepEquals(leftDocument.RootElement, rightDocument.RootElement) &&
                JsonNumbersMatch(leftDocument.RootElement, rightDocument.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static bool JsonNumbersMatch(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number)
        {
            if (!decimal.TryParse(left.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var leftNumber) ||
                !decimal.TryParse(right.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rightNumber))
                return left.GetRawText() == right.GetRawText();
            var leftBits = decimal.GetBits(leftNumber);
            var rightBits = decimal.GetBits(rightNumber);
            return leftNumber == rightNumber && (leftBits[3] >> 16 & 0x7f) == (rightBits[3] >> 16 & 0x7f);
        }

        if (left.ValueKind == JsonValueKind.Array)
            return left.GetArrayLength() == right.GetArrayLength() &&
                left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => JsonNumbersMatch(pair.First, pair.Second));

        if (left.ValueKind != JsonValueKind.Object)
            return true;

        var leftProperties = left.EnumerateObject().ToArray();
        var rightProperties = right.EnumerateObject().ToArray();
        if (leftProperties.Length != rightProperties.Length ||
            leftProperties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != leftProperties.Length ||
            rightProperties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != rightProperties.Length)
            return false;

        var rightByName = rightProperties.ToDictionary(property => property.Name, StringComparer.Ordinal);
        return leftProperties.All(property => rightByName.TryGetValue(property.Name, out var other) &&
            JsonNumbersMatch(property.Value, other.Value));
    }

    internal async Task<BlueprintStagingSyncResult> SyncRepositoryToStagingAsync(ReeveDbContext dbContext, BlueprintRepository repo, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken)
    {
        repo.MarkSyncInProgress();

        try
        {
            var client = httpClientFactory.CreateClient("blueprints");
            var token = repo.CredentialId is Guid credId && !CredentialWithheld(repo)
                ? await credentialStore.GetTokenAsync(credId, cancellationToken)
                : null;

            var currentSha = await GetCurrentCommitShaAsync(client, repo, token, cancellationToken);

            if (currentSha == null && CredentialWithheld(repo))
                throw new Reeve.Application.Repositories.RepositoryCredentialWithheldException(repo.Url);

            if (currentSha == null && !fetchWhenRevisionUnknown)
            {
                repo.MarkSyncSuccess(repo.LastCommitSha);
                return new BlueprintStagingSyncResult(BlueprintStagingSyncOutcome.Unchanged, repo.LastCommitSha);
            }

            if (currentSha != null && currentSha == repo.LastCommitSha &&
                await IsLiveCatalogMaterializedAsync(dbContext, repo.Id, cancellationToken))
            {
                repo.MarkSyncSuccess(currentSha);
                return new BlueprintStagingSyncResult(BlueprintStagingSyncOutcome.Unchanged, repo.LastCommitSha);
            }

            var manifestUrl = BuildManifestUrl(repo);
            var manifestResponse = await SendAuthorizedGetAsync(client, manifestUrl, repo.Url, token, cancellationToken);
            manifestResponse.EnsureSuccessStatusCode();

            var manifestContent = await manifestResponse.Content.ReadAsStringAsync(cancellationToken);
            var manifestDoc = JsonDocument.Parse(manifestContent);

            if (!manifestDoc.RootElement.TryGetProperty("schemaVersion", out var schemaVersionEl) ||
                schemaVersionEl.GetInt32() != 1)
            {
                throw new InvalidBlueprintManifestException("schemaVersion must be 1");
            }

            if (!manifestDoc.RootElement.TryGetProperty("blueprints", out var blueprintsEl) ||
                blueprintsEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidBlueprintManifestException("blueprints array is required");
            }

            var now = clock.UtcNow;
            var stagedIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var blueprintEl in blueprintsEl.EnumerateArray())
            {
                BlueprintManifestEntry? manifestEntry;
                try
                {
                    manifestEntry = JsonSerializer.Deserialize<BlueprintManifestEntry>(blueprintEl.GetRawText(),
                        CaseInsensitiveJson);
                }
                catch (JsonException ex)
                {
                    throw new InvalidBlueprintManifestException($"a blueprint entry is not a valid manifest entry: {ex.Message}");
                }

                if (manifestEntry is null)
                    throw new InvalidBlueprintManifestException("blueprint entry is required");

                ValidateManifestEntry(manifestEntry);
                if (!stagedIds.Add(manifestEntry.Id))
                    throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' is listed more than once");

                var fileUrl = BuildFileUrl(repo, manifestEntry.File);
                var contentResponse = await SendAuthorizedGetAsync(client, fileUrl, repo.Url, token, cancellationToken);
                contentResponse.EnsureSuccessStatusCode();
                var contentJson = await contentResponse.Content.ReadAsStringAsync(cancellationToken);

                if (contentJson.Length > MaxManifestSizeBytes)
                {
                    await WriteSchemaRejectedAuditAsync(
                        manifestEntry.Id, "content exceeds 2 MiB size limit", cancellationToken);
                    throw new InvalidBlueprintManifestException(
                        $"blueprint '{manifestEntry.Id}' content exceeds the 2 MiB size limit");
                }

                try
                {
                    using var contentDoc = JsonDocument.Parse(contentJson);
                    BlueprintInputSchemaValidator.ValidateAndParse(manifestEntry.Id, contentDoc.RootElement);
                }
                catch (InvalidBlueprintInputSchemaException ex)
                {
                    await WriteSchemaRejectedAuditAsync(manifestEntry.Id, ex.Message, cancellationToken);
                    throw new InvalidBlueprintManifestException(ex.Message);
                }

                var isTampered = !VerifyChecksum(contentJson, manifestEntry.Checksum);

                var stagingEntry = new BlueprintRepositoryReleaseStaging(
                    Guid.NewGuid(), repo.Id, manifestEntry.Id, manifestEntry.Version,
                    manifestEntry.Checksum, isTampered, now);
                dbContext.BlueprintRepositoryReleasesStagings.Add(stagingEntry);

                await WriteBlueprintBlobAsync(stagingEntry.StagingManifestKey, blueprintEl.GetRawText(), cancellationToken);
                await WriteBlueprintBlobAsync(stagingEntry.StagingContentKey, contentJson, cancellationToken);
            }

            repo.MarkSyncSuccess(repo.LastCommitSha);

            return new BlueprintStagingSyncResult(BlueprintStagingSyncOutcome.Changed, currentSha);
        }
        catch (Exception ex) when (IsWithheldCredentialFailure(repo, ex))
        {
            throw MarkWithheld(repo, ex);
        }
        catch (InvalidBlueprintManifestException ex)
        {
            repo.MarkSyncError(ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            repo.MarkSyncError(ex.Message);
            throw;
        }
    }

    private static bool CredentialWithheld(BlueprintRepository repo) =>
        repo.CredentialId is not null && !Reeve.Infrastructure.Repositories.RepositoryAuthorization.CredentialCanBeScopedTo(repo.Url);

    private static bool IsWithheldCredentialFailure(BlueprintRepository repo, Exception ex) =>
        CredentialWithheld(repo) && ex is not OperationCanceledException;

    private static Reeve.Application.Repositories.RepositoryCredentialWithheldException MarkWithheld(BlueprintRepository repo, Exception ex)
    {
        var withheld = ex as Reeve.Application.Repositories.RepositoryCredentialWithheldException
            ?? new Reeve.Application.Repositories.RepositoryCredentialWithheldException(repo.Url, ex);
        repo.MarkSyncError(withheld.Message);
        return withheld;
    }

    private void RecordBoundaryEgressBlock(SsrfBlockedException ex, string url, Guid actorUserId)
        => blockedEgressRecorder.Record(new BlockedEgressSignal(
            Host: ex.Host,
            Port: ex.Port,
            Scheme: Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Scheme : null,
            ResolvedIp: ex.ResolvedIp?.ToString(),
            Reason: ex.Reason.ToString(),
            Subsystem: "core:blueprints",
            PluginTypeId: null,
            PluginInstanceId: null,
            WorkflowExecutionId: null,
            ActorUserId: actorUserId));

    private static void ValidateRepositoryUrl(string url, string? rawUrlTemplate)
    {
        if (string.IsNullOrWhiteSpace(rawUrlTemplate))
            return;

        if (!rawUrlTemplate.Contains(BranchPlaceholder, StringComparison.Ordinal) ||
            !rawUrlTemplate.Contains(PathPlaceholder, StringComparison.Ordinal))
        {
            throw new InvalidBlueprintRepositoryUrlException(url);
        }

        if (!Uri.TryCreate(rawUrlTemplate.Replace(BranchPlaceholder, "main").Replace(PathPlaceholder, "reeve-blueprints.json"), UriKind.Absolute, out _))
            throw new InvalidBlueprintRepositoryUrlException(url);
    }

    private async Task WriteSchemaRejectedAuditAsync(string blueprintId, string reason, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var scopedAuditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await scopedAuditWriter.WriteAsync(
            new AuditEntry(null, "blueprint.schema.rejected", "Blueprint", Guid.Empty,
                new { Id = blueprintId, reason }),
            cancellationToken);
    }

    private static void ValidateManifestEntry(BlueprintManifestEntry manifestEntry)
    {
        if (string.IsNullOrWhiteSpace(manifestEntry.Id))
            throw new InvalidBlueprintManifestException("blueprint id is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Name))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' name is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Version))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' version is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.File))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' file is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Checksum))
            throw new InvalidBlueprintManifestException($"blueprint '{manifestEntry.Id}' checksum is required");
    }

    private static Task<HttpResponseMessage> SendAuthorizedGetAsync(
        HttpClient client, string url, string repoUrl, string? token, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        Reeve.Infrastructure.Repositories.RepositoryAuthorization.ApplyIfScoped(request, repoUrl, token);
        return client.SendAsync(request, cancellationToken);
    }

    internal static async Task<string?> GetCurrentCommitShaAsync(HttpClient client, BlueprintRepository repo, string? token, CancellationToken cancellationToken)
    {
        try
        {
            if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri))
                return null;

            if (uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase))
            {
                var segments = uri.AbsolutePath.Trim('/').Split('/');
                if (segments.Length < 2)
                    return null;
                var owner = segments[0];
                var repoName = segments[1];
                var apiUrl = $"https://api.github.com/repos/{owner}/{repoName}/commits/{repo.EffectiveRef}";
                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                req.Headers.Add("Accept", "application/vnd.github.sha");
                req.Headers.Add("User-Agent", Reeve.Infrastructure.Versioning.HostUserAgent.Value);
                Reeve.Infrastructure.Repositories.RepositoryAuthorization.ApplyIfScoped(req, repo.Url, token);
                var response = await client.SendAsync(req, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    return null;
                return await response.Content.ReadAsStringAsync(cancellationToken);
            }
            else if (uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
            {
                var projectPath = Reeve.Infrastructure.Repositories.RepositoryAuthorization.GitLabProjectPathOf(repo.Url);
                if (!projectPath.Contains('/'))
                    return null;
                var authority = uri.Scheme == Uri.UriSchemeHttps ? uri.Authority : uri.Host;
                var apiUrl = $"https://{authority}/api/v4/projects/{Uri.EscapeDataString(projectPath)}/repository/commits/{Uri.EscapeDataString(repo.EffectiveRef)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                Reeve.Infrastructure.Repositories.RepositoryAuthorization.ApplyIfScoped(req, repo.Url, token);
                var response = await client.SendAsync(req, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    return null;
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("id", out var idEl))
                    return idEl.GetString();
                return null;
            }
            else
            {
                var manifestUrl = BuildManifestUrl(repo);
                var manifestResponse = await SendAuthorizedGetAsync(client, manifestUrl, repo.Url, token, cancellationToken);
                if (!manifestResponse.IsSuccessStatusCode)
                    return null;
                var manifestBytes = await manifestResponse.Content.ReadAsByteArrayAsync(cancellationToken);
                var manifestHash = SHA256.HashData(manifestBytes);
                return "content:" + Convert.ToHexString(manifestHash).ToLowerInvariant();
            }
        }
        catch
        {
            return null;
        }
    }

    private static string BuildManifestUrl(BlueprintRepository repo)
    {
        if (!string.IsNullOrWhiteSpace(repo.RawUrlTemplate))
        {
            var path = repo.Path.TrimEnd('/') + "/reeve-blueprints.json";
            return repo.RawUrlTemplate
                .Replace(BranchPlaceholder, repo.EffectiveRef)
                .Replace(PathPlaceholder, path.TrimStart('/'));
        }

        if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri))
            return repo.Url;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2)
            return repo.Url;

        var owner = segments[0];
        var repoName = segments[1];
        var pathPart = repo.Path.Trim('/');
        var filePath = string.IsNullOrWhiteSpace(pathPart) ? "reeve-blueprints.json" : $"{pathPart}/reeve-blueprints.json";

        if (uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase))
            return $"https://raw.githubusercontent.com/{owner}/{repoName}/{repo.EffectiveRef}/{filePath}";
        else if (uri.Host.Equals("gitlab.com", StringComparison.OrdinalIgnoreCase))
            return $"https://gitlab.com/{owner}/{repoName}/-/raw/{repo.EffectiveRef}/{filePath}";
        else if (IsSelfHostedGitLab(uri))
            return BuildGitLabApiRawUrl(uri.Host, owner, repoName, filePath, repo.EffectiveRef);

        return repo.Url;
    }

    private static string BuildFileUrl(BlueprintRepository repo, string file)
    {
        if (!string.IsNullOrWhiteSpace(repo.RawUrlTemplate))
        {
            return repo.RawUrlTemplate
                .Replace(BranchPlaceholder, repo.EffectiveRef)
                .Replace(PathPlaceholder, file.TrimStart('/'));
        }

        if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri))
            return repo.Url;

        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2)
            return repo.Url;

        var owner = segments[0];
        var repoName = segments[1];
        var filePath = file.TrimStart('/');

        if (uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase))
            return $"https://raw.githubusercontent.com/{owner}/{repoName}/{repo.EffectiveRef}/{filePath}";
        else if (uri.Host.Equals("gitlab.com", StringComparison.OrdinalIgnoreCase))
            return $"https://gitlab.com/{owner}/{repoName}/-/raw/{repo.EffectiveRef}/{filePath}";
        else if (IsSelfHostedGitLab(uri))
            return BuildGitLabApiRawUrl(uri.Host, owner, repoName, filePath, repo.EffectiveRef);

        return repo.Url;
    }

    private static bool IsSelfHostedGitLab(Uri uri) =>
        !uri.Host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase)
        && !uri.Host.Equals("gitlab.com", StringComparison.OrdinalIgnoreCase)
        && uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase);

    private static string BuildGitLabApiRawUrl(string host, string owner, string repoName, string filePath, string effectiveRef)
    {
        var projectPath = Uri.EscapeDataString($"{owner}/{repoName}");
        var encodedFile = Uri.EscapeDataString(filePath.TrimStart('/'));
        var encodedRef = Uri.EscapeDataString(effectiveRef);
        return $"https://{host}/api/v4/projects/{projectPath}/repository/files/{encodedFile}/raw?ref={encodedRef}";
    }

    private static bool VerifyChecksum(string content, string expectedChecksum)
    {
        if (string.IsNullOrWhiteSpace(expectedChecksum))
            return false;

        var expected = expectedChecksum.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? expectedChecksum["sha256:".Length..]
            : expectedChecksum;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        var actual = Convert.ToHexString(bytes).ToLowerInvariant();

        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record GatedNode(string NodeId, string BlockTypeId);

    private (bool hasCSharp, IReadOnlyCollection<string> nodeIds) DetectCSharpScriptNodes(string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            var root = doc.RootElement;
            var definition = root.ValueKind == JsonValueKind.Object
                ? EveryCasing(root, "definitionJson").LastOrDefault()
                : default;
            var definitionJson = definition.ValueKind switch
            {
                JsonValueKind.String => definition.GetString(),
                JsonValueKind.Undefined => contentJson,
                _ => definition.GetRawText(),
            };
            if (!TryFindGatedNodes(definitionJson, blockRegistry, out var gatedNodes))
                return (false, []);
            return (gatedNodes.Count > 0, gatedNodes.Select(node => node.NodeId).ToList());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException && !DatabaseContention.IsDatabaseFault(ex))
        {
            return (false, []);
        }
    }

    private static bool TryFindGatedNodes(
        string? definitionJson, Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks, out IReadOnlyList<GatedNode> gatedNodes)
    {
        var found = new List<GatedNode>();
        gatedNodes = found;
        if (string.IsNullOrWhiteSpace(definitionJson))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(definitionJson);
            CollectGatedNodes(doc.RootElement, blocks, found);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException && !DatabaseContention.IsDatabaseFault(ex))
        {
            gatedNodes = [];
            return false;
        }
    }

    private static bool IsGatedBlock(string? blockTypeId, Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks) =>
        !string.IsNullOrWhiteSpace(blockTypeId)
        && (WorkflowScriptingSwitch.IsScriptBlockId(blockTypeId) || blocks.Find(blockTypeId)?.IsPrivileged == true);

    private static void CollectGatedNodes(
        JsonElement canvas, Reeve.Infrastructure.Automations.WorkflowBlockRegistry blocks, List<GatedNode> found)
    {
        if (canvas.ValueKind != JsonValueKind.Object)
            return;

        foreach (var nodes in EveryCasing(canvas, "nodes").Where(n => n.ValueKind == JsonValueKind.Array))
        {
            foreach (var node in nodes.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object))
            {
                var gatedType = EveryCasing(node, "blockTypeId").Concat(EveryCasing(node, "type"))
                    .Where(t => t.ValueKind == JsonValueKind.String)
                    .Select(t => t.GetString())
                    .FirstOrDefault(t => IsGatedBlock(t, blocks));
                if (gatedType is not null)
                {
                    found.Add(new GatedNode(
                        EveryCasing(node, "id")
                            .Where(i => i.ValueKind == JsonValueKind.String)
                            .Select(i => i.GetString())
                            .FirstOrDefault() ?? "unknown",
                        gatedType));
                }

                foreach (var subCanvases in EveryCasing(node, "subCanvases").Where(c => c.ValueKind == JsonValueKind.Object))
                {
                    foreach (var subCanvas in subCanvases.EnumerateObject())
                        CollectGatedNodes(subCanvas.Value, blocks, found);
                }
            }
        }
    }

    private static IEnumerable<JsonElement> EveryCasing(JsonElement element, string name) =>
        element.EnumerateObject()
            .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(property => property.Value);

    internal static (IReadOnlyDictionary<string, string>? Devices, IReadOnlyDictionary<string, string>? Rooms)
        BuildLocalReferenceMappings(
            IReadOnlyList<BlueprintInputDefinition> inputDefinitions,
            IReadOnlyDictionary<string, object?> bindings)
    {
        var devices = new Dictionary<string, string>();
        var rooms = new Dictionary<string, string>();

        foreach (var input in inputDefinitions)
        {
            if (!bindings.TryGetValue(input.Name, out var bound) || bound == null)
                continue;

            var raw = bound is JsonElement { ValueKind: JsonValueKind.String } el ? el.GetString() : bound as string;
            if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var id))
                continue;

            var canonical = id.ToString("D");
            switch (input.Selector)
            {
                case DeviceSelector:
                    devices[canonical] = canonical;
                    break;
                case RoomSelector:
                    rooms[canonical] = canonical;
                    break;
            }
        }

        return (devices.Count > 0 ? devices : null, rooms.Count > 0 ? rooms : null);
    }

    private async Task WriteHistorySnapshotAsync(
        BlueprintInstall? historyRow, string contentJson, string bindingsJson, CancellationToken cancellationToken)
    {
        if (historyRow is null)
            return;

        await BlueprintInstallHistory.WriteSnapshotAsync(
            MarketplaceStorage, historyRow, new MarketplaceInstallSnapshot(contentJson, bindingsJson), cancellationToken);
    }

    private async Task PruneHistoryAsync(BlueprintInstall? historyRow, BlueprintInstallation installation)
    {
        if (historyRow is null)
            return;

        try
        {
            await BlueprintInstallHistory.PruneAsync(
                db, clock, marketplaceOptions.Value.KeepLastVersions, installation.RepositoryId, installation.BlueprintId,
                installation.InstalledByUserId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pruning the install history of blueprint {BlueprintId} failed.", installation.BlueprintId);
        }
    }

    private async Task<string?> ReadBlueprintBlobAsync(string key, CancellationToken ct)
    {
        var bytes = await BlueprintCacheStorage.GetBytesAsync(key, ct);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    private async Task<bool> IsLiveCatalogMaterializedAsync(
        ReeveDbContext dbContext, Guid repositoryId, CancellationToken ct)
    {
        var entries = await dbContext.BlueprintCacheEntries
            .AsNoTracking()
            .Where(e => e.RepositoryId == repositoryId)
            .ToListAsync(ct);

        if (entries.Count == 0)
            return false;

        foreach (var entry in entries)
        {
            if (!await BlueprintCacheStorage.ExistsAsync(entry.ManifestKey, ct))
                return false;
            if (!await BlueprintCacheStorage.ExistsAsync(entry.ContentKey, ct))
                return false;
        }

        return true;
    }

    private async Task WriteBlueprintBlobAsync(string key, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await BlueprintCacheStorage.PutBytesAsync(key, bytes, options: null, ct);
    }

    private static BlueprintRepositoryDto MapToDto(BlueprintRepository repo)
    {
        return new BlueprintRepositoryDto(
            repo.Id,
            repo.Name,
            repo.Url,
            repo.Branch,
            repo.Path,
            repo.RawUrlTemplate,
            repo.LastFetchedUtc,
            repo.LastCommitSha,
            repo.LastSyncStatus.ToString(),
            repo.LastSyncError,
            repo.Enabled,
            repo.TrustLevel.ToString(),
            repo.CreatedByUserId,
            repo.CreatedUtc,
            repo.CredentialId,
            repo.OwnerIndexId);
    }
}
