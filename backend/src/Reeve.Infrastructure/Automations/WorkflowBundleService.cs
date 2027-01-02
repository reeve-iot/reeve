using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Devices.MissingReferences;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.PluginAbstractions.Automations;
using Reeve.Contracts;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Scenes;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;
namespace Reeve.Infrastructure.Automations;

public sealed partial class WorkflowBundleService(
    ReeveDbContext db,
    ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext workflowDb,
    ISystemClock clock,
    IWorkflowService workflowService,
    WorkflowDraftPublisher draftPublisher,
    IObjectFindings findings,
    ReeveWorkflow.Core.Hosting.IWorkflowDefinitionSecrets secrets,
    Reeve.Application.Configuration.IDeploymentCapabilities capabilities,
    Reeve.Application.Scenes.ISceneService sceneService,
    IBusinessEvents events,
    WorkflowExpressionNames expressionNames) : IWorkflowBundleService
{
    private const long MaxBundleSizeBytes = 5 * 1024 * 1024;
    private const int MaxBundleFiles = 50;
    private const long MaxBundleEntryBytes = 5 * 1024 * 1024;
    private const long MaxBundleUncompressedBytes = 20 * 1024 * 1024;

    [GeneratedRegex(@"^[a-z0-9-]+$")]
    private static partial Regex SlugValidationRegex { get; }


    [GeneratedRegex(@"^(manifest\.json|README\.md|workflows/[a-z0-9-]+\.json|scenes/[a-z0-9-]+\.json)$")]
    private static partial Regex EntryPathValidationRegex { get; }

    [GeneratedRegex(@"[^a-z0-9-]")]
    private static partial Regex InvalidCharactersRegex { get; }


    [GeneratedRegex(@"-+")]
    private static partial Regex MultipleHyphensRegex { get; }

    public async Task<byte[]> ExportBundleAsync(
        Guid userId,
        IReadOnlyCollection<Guid> workflowIds,
        IReadOnlyCollection<Guid> sceneIds,
        CancellationToken cancellationToken = default)
    {
        var workflows = await workflowDb.Workflows
            .AsNoTracking()
            .Include(w => w.CurrentVersion)
            .Include(w => w.DraftVersion)
            .Where(w => workflowIds.Contains(w.Id) && w.CreatedByUserId == userId)
            .ToListAsync(cancellationToken);

        var scenes = await db.Scenes
            .AsNoTracking()
            .Where(s => sceneIds.Contains(s.Id) && s.CreatedByUserId == userId)
            .Include(s => s.DeviceActions)
            .ToListAsync(cancellationToken);

        if (workflows.Count != workflowIds.Count)
            throw new InvalidOperationException("One or more workflows not found or access denied");

        if (scenes.Count != sceneIds.Count)
            throw new InvalidOperationException("One or more scenes not found or access denied");

        using var memoryStream = new MemoryStream();
        using (var zipArchive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var workflowExports = new Dictionary<string, WorkflowExportDto>();
            var workflowManifestItems = new List<BundleManifestItem>();
            var usedWorkflowSlugs = new HashSet<string>();
            var usedSceneSlugs = new HashSet<string>();

            foreach (var workflow in workflows)
            {
                var slug = SanitizeSlug(workflow.Name);
                var finalSlug = GetUniqueSlug(slug, usedWorkflowSlugs);
                usedWorkflowSlugs.Add(finalSlug);

                var shown = workflow.CurrentVersion ?? workflow.DraftVersion;
                var exportDto = new WorkflowExportDto(
                    SchemaVersion: "1.0",
                    ExportedAtUtc: clock.UtcNow,
                    Name: workflow.Name,
                    Description: workflow.Description,
                    DefinitionJson: expressionNames.WithStandaloneNames(
                        shown?.DefinitionJson is { } definition ? secrets.Mask(definition) : null),
                    InputParametersJson: shown?.InputParametersJson,
                    OutputParametersJson: shown?.OutputParametersJson,
                    ExecutionTimeoutSeconds: workflow.ExecutionTimeoutSeconds,
                    RetryPolicyJson: workflow.RetryPolicyJson,
                    Mode: workflow.Mode.ToString(),
                    MaxConcurrentRuns: workflow.MaxConcurrentRuns,
                    MaxQueuedRuns: workflow.MaxQueuedRuns,
                    OverflowBehavior: workflow.OverflowBehavior.ToString());

                workflowExports[finalSlug] = exportDto;
                workflowManifestItems.Add(new BundleManifestItem(finalSlug, workflow.Name, workflow.Description, workflow.Id));

                var json = JsonSerializer.Serialize(exportDto, JsonSerializerOptionsDefaults.CanonicalWire);
                var entry = zipArchive.CreateEntry($"workflows/{finalSlug}.json");
                await using var entryStream = await entry.OpenAsync(cancellationToken);
                await entryStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), cancellationToken);
            }

            var sceneExports = new Dictionary<string, SceneExportDto>();
            var sceneManifestItems = new List<BundleManifestItem>();

            foreach (var scene in scenes)
            {
                var slug = SanitizeSlug(scene.Name);
                var finalSlug = GetUniqueSlug(slug, usedSceneSlugs);
                usedSceneSlugs.Add(finalSlug);

                var actions = scene.OrderedDeviceActions.Select(a => new SceneExportDeviceActionDto(
                    a.LogicalDeviceId,
                    a.CapabilityKey,
                    a.TargetValueJson)).ToArray();

                var exportDto = new SceneExportDto(
                    SchemaVersion: "1.0",
                    ExportedAtUtc: clock.UtcNow,
                    Name: scene.Name,
                    Description: scene.Description,
                    Icon: scene.Icon,
                    Color: scene.Color,
                    IsEnabled: scene.IsEnabled,
                    Actions: actions);

                sceneExports[finalSlug] = exportDto;
                sceneManifestItems.Add(new BundleManifestItem(finalSlug, scene.Name, scene.Description));

                var json = JsonSerializer.Serialize(exportDto, JsonSerializerOptionsDefaults.CanonicalWire);
                var entry = zipArchive.CreateEntry($"scenes/{finalSlug}.json");
                await using var entryStream = await entry.OpenAsync(cancellationToken);
                await entryStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), cancellationToken);
            }

            var manifest = new BundleManifest(
                SchemaVersion: "1.0",
                Name: $"Bundle-{clock.UtcNow:yyyyMMdd-HHmmss}",
                Description: null,
                Author: null,
                License: null,
                CreatedAtUtc: clock.UtcNow,
                RequiredPluginIds: Array.Empty<string>(),
                Workflows: workflowManifestItems,
                Scenes: sceneManifestItems);

            var manifestJson = JsonSerializer.Serialize(manifest, JsonSerializerOptionsDefaults.CanonicalWire);
            var manifestEntry = zipArchive.CreateEntry("manifest.json");
            await using var manifestStream = await manifestEntry.OpenAsync(cancellationToken);
            await manifestStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(manifestJson), cancellationToken);
        }

        return memoryStream.ToArray();
    }

    private static bool IsImportRefusal(Exception exception) =>
        exception is ReeveWorkflow.Core.Compilation.WorkflowDoesNotCompileException
            or ReeveWorkflow.Core.Execution.InvalidWorkflowDefinitionException;

    public async Task<BundleImportValidationResult> ValidateBundleAsync(
        byte[] bundleData,
        CancellationToken cancellationToken = default)
    {
        using var zipArchive = OpenBundle(bundleData);

        var manifest = await ReadManifestAsync(zipArchive, cancellationToken);
        ValidateManifestSlugs(manifest);
        var bundleSourceIds = SourceIdTexts(manifest);
        var workflowValidations = new Dictionary<string, WorkflowImportValidationResult>();
        var allMissingBlockTypeIds = new HashSet<string>();
        var allDeviceRefs = new HashSet<string>();
        var allRoomRefs = new HashSet<string>();
        var missingSceneIds = new HashSet<string>();

        foreach (var workflowItem in manifest.Workflows)
        {
            var validation = await ValidateWorkflowEntryAsync(zipArchive, workflowItem, bundleSourceIds, cancellationToken);
            workflowValidations[workflowItem.Slug] = validation;

            foreach (var blockTypeId in validation.MissingBlockTypeIds)
                allMissingBlockTypeIds.Add(blockTypeId);

            foreach (var deviceRef in validation.DeviceReferenceIds)
                allDeviceRefs.Add(deviceRef);

            foreach (var roomRef in validation.RoomReferenceIds)
                allRoomRefs.Add(roomRef);
        }

        foreach (var sceneItem in manifest.Scenes)
        {
            var sceneEntry = zipArchive.GetEntry($"scenes/{sceneItem.Slug}.json");
            if (sceneEntry == null)
            {
                missingSceneIds.Add(sceneItem.Slug);
            }
        }

        return new BundleImportValidationResult(
            MissingBlockTypeIds: allMissingBlockTypeIds.ToArray(),
            MissingSceneIds: missingSceneIds.ToArray(),
            WorkflowValidations: workflowValidations,
            DeviceReferenceIds: allDeviceRefs.ToArray(),
            RoomReferenceIds: allRoomRefs.ToArray());
    }

    private async Task<WorkflowImportValidationResult> ValidateWorkflowEntryAsync(
        ZipArchive zipArchive, BundleManifestItem workflowItem, HashSet<string> bundleSourceIds, CancellationToken cancellationToken)
    {
        var workflowEntry = zipArchive.GetEntry($"workflows/{workflowItem.Slug}.json");
        if (workflowEntry == null)
        {
            throw new InvalidOperationException($"Workflow file not found: workflows/{workflowItem.Slug}.json");
        }

        var json = await ReadEntryAsync(workflowEntry, cancellationToken);

        using var workflowDocument = ParseEntry(json, $"workflows/{workflowItem.Slug}.json", text => JsonDocument.Parse(text));
        var workflowRoot = workflowDocument.RootElement;
        if (!TryGetPropertyIgnoreCase(workflowRoot, "definitionJson", out var definitionElement))
        {
            throw new InvalidOperationException(
                $"Workflow file is missing the definitionJson property: workflows/{workflowItem.Slug}.json");
        }

        WorkflowImportValidationResult validation;
        try
        {
            validation = await workflowService.ValidateWorkflowImportAsync(
                definitionElement.GetString(), StringProperty(workflowRoot, "inputParametersJson"),
                StringProperty(workflowRoot, "outputParametersJson"), cancellationToken);
        }
        catch (Exception refusal) when (IsImportRefusal(refusal))
        {
            throw new BundleWorkflowRefusedException(workflowItem.Slug, refusal);
        }

        return validation with
        {
            MissingWorkflowIds = validation.MissingWorkflowIds.Where(id => !bundleSourceIds.Contains(id)).ToArray()
        };
    }

    public async Task<BundleBulkImportResult> ImportBundleAsync(
        Guid userId,
        byte[] bundleData,
        BundleImportRequest importRequest,
        CancellationToken cancellationToken = default)
    {
        foreach (var imported in importRequest.Workflows.Values)
            WorkflowScriptingSwitch.Ensure(capabilities, imported.DefinitionJson, "This bundle holds a workflow with a C# script block and cannot be imported.");

        var validation = await ValidateBundleAsync(bundleData, cancellationToken);
        if (validation.MissingBlockTypeIds.Count > 0)
            throw new InvalidOperationException($"Missing block types: {string.Join(", ", validation.MissingBlockTypeIds)}");

        var missingWorkflowIds = validation.WorkflowValidations.Values.SelectMany(v => v.MissingWorkflowIds).Distinct().ToArray();
        if (missingWorkflowIds.Length > 0)
            throw new WorkflowImportMissingWorkflowsException(missingWorkflowIds);

        if (importRequest.Scenes.Count > 0)
        {
            var sceneDeviceIds = importRequest.Scenes.Values
                .SelectMany(scene => scene.Actions)
                .Select(action => MappedDeviceId(importRequest, action.DeviceId))
                .ToArray();
            await sceneService.EnsureCanCreateSceneAsync(userId, sceneDeviceIds, cancellationToken);
        }

        var importedWorkflowIds = new List<Guid>();
        var importedSceneIds = new List<Guid>();
        var sourceIdsBySlug = importRequest.Manifest.Workflows
            .Where(item => item.SourceId is not null)
            .ToDictionary(item => item.Slug, item => item.SourceId!.Value);
        var copiesBySourceId = new Dictionary<Guid, Guid>();
        var sourceIds = sourceIdsBySlug.Values.ToHashSet();
        var stillCallingSources = new List<WorkflowResponse>();
        var importedById = new Dictionary<Guid, CreateWorkflowResponse>();

        await using (var tx = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await findings.LockAsync(cancellationToken);
            using (BundleImportedWorkflows.Begin(sourceIds, copiesBySourceId.Values))
            {
                foreach (var slug in CalleesFirst(importRequest.Manifest, importRequest.Workflows, sourceIdsBySlug))
                {
                    var workflowExport = importRequest.Workflows[slug];
                    var name = OverriddenName(importRequest.WorkflowNameOverrides, slug, workflowExport.Name);

                    workflowExport = workflowExport with { DefinitionJson = workflowExport.DefinitionJson is { } written ? SubWorkflowReferences.Rewrite(written, copiesBySourceId) : null };
                    var workflowImportRequest = new WorkflowImportRequest(
                        Definition: workflowExport,
                        OverrideName: name,
                        FolderId: importRequest.FolderId,
                        DeviceIdMapping: importRequest.DeviceIdMapping,
                        RoomIdMapping: importRequest.RoomIdMapping);

                    CreateWorkflowResponse importedWorkflow;
                    try
                    {
                        importedWorkflow = await workflowService.ImportWorkflowAsync(userId, workflowImportRequest, cancellationToken);
                    }
                    catch (Exception refusal) when (IsImportRefusal(refusal))
                    {
                        throw new BundleWorkflowRefusedException(slug, refusal);
                    }
                    importedWorkflowIds.Add(importedWorkflow.Workflow.Id);
                    importedById[importedWorkflow.Workflow.Id] = importedWorkflow;
                    if (sourceIdsBySlug.TryGetValue(slug, out var sourceId))
                        copiesBySourceId[sourceId] = importedWorkflow.Workflow.Id;
                    if (SubWorkflowReferences.Read(workflowExport.DefinitionJson).Any(sourceIds.Contains))
                        stillCallingSources.Add(importedWorkflow.Workflow);
                }

                foreach (var (slug, sceneExport) in importRequest.Scenes)
                {
                    var scene = BuildImportedScene(userId, importRequest, slug, sceneExport);

                    db.Scenes.Add(scene);
                    importedSceneIds.Add(scene.Id);
                }
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await MissingReferenceNotes.NoteAsync(db, null, events, HomeObjectKind.Scene, importedSceneIds, clock.UtcNow, cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505", ConstraintName: "IX_scenes_Name" })
            {
                throw new DuplicateResourceException(SceneService.SceneNameTakenMessage, ex);
            }

            await SettleScenesAsync(importedSceneIds, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }

        var notPointed = await RepointStillCallingSourcesAsync(userId, stillCallingSources, copiesBySourceId);

        var published = (await draftPublisher.PublishAsync(userId, [.. importedWorkflowIds.Where(id => !notPointed.ContainsKey(id))]))
            .ToDictionary(publication => publication.WorkflowId);
        var publications = importedWorkflowIds
            .Select(id => notPointed.GetValueOrDefault(id) ?? published[id])
            .Select(publication => publication with
            {
                WorkflowName = importedById[publication.WorkflowId].Workflow.Name,
                DroppedSecrets = importedById[publication.WorkflowId].DroppedSecrets,
            })
            .ToList();
        return new BundleBulkImportResult(importedWorkflowIds, importedSceneIds, publications);
    }

    private async Task SettleScenesAsync(IReadOnlyCollection<Guid> sceneIds, CancellationToken cancellationToken) =>
        await findings.SettleAsync([.. sceneIds.Select(id => new FindingObject(SceneService.SceneObjectKind, id))],
            await new SceneActionReferenceSource(db).ReadForObjectsAsync(sceneIds, cancellationToken), clock.UtcNow, cancellationToken);

    private static string OverriddenName(IReadOnlyDictionary<string, string>? overrides, string slug, string fallback) =>
        overrides?.TryGetValue(slug, out var overriddenName) == true
            ? overriddenName
            : fallback;

    private Scene BuildImportedScene(Guid userId, BundleImportRequest importRequest, string slug, SceneExportDto sceneExport)
    {
        var name = importRequest.SceneNameOverrides?.TryGetValue(slug, out var overriddenName) == true
            ? overriddenName
            : sceneExport.Name;

        var scene = new Scene(
            Guid.NewGuid(),
            name,
            sceneExport.Description,
            sceneExport.Icon,
            sceneExport.Color,
            sceneExport.IsEnabled,
            userId,
            clock.UtcNow);

        foreach (var action in sceneExport.Actions)
        {
            var mappedDeviceId = MappedDeviceId(importRequest, action.DeviceId);

            var sceneAction = new SceneDeviceAction(
                Guid.NewGuid(),
                scene.Id,
                mappedDeviceId,
                action.CapabilityKey,
                action.TargetValueJson,
                clock.UtcNow);

            scene.AddDeviceAction(sceneAction);
        }

        return scene;
    }

    private async Task<Dictionary<Guid, ImportedWorkflowPublication>> RepointStillCallingSourcesAsync(
        Guid userId, List<WorkflowResponse> stillCallingSources, Dictionary<Guid, Guid> copiesBySourceId)
    {
        var notPointed = new Dictionary<Guid, ImportedWorkflowPublication>();
        foreach (var imported in stillCallingSources)
        {
            try
            {
                var pointed = SubWorkflowReferences.Rewrite(imported.DefinitionJson, copiesBySourceId);
                await workflowService.UpdateWorkflowAsync(userId, imported.Id, new UpdateWorkflowRequest(
                    imported.Name, imported.Description, pointed, imported.InputParametersJson, imported.OutputParametersJson,
                    imported.HostMetadata, imported.ExecutionTimeoutSeconds, imported.RetryPolicyJson, ChangeMessage: null, AutoPublish: false,
                    imported.Mode, imported.MaxConcurrentRuns, imported.MaxQueuedRuns, imported.OverflowBehavior), CancellationToken.None);
            }
            catch (Exception failure)
            {
                notPointed[imported.Id] = new ImportedWorkflowPublication(
                    imported.Id, WorkflowSaveOutcome.DraftNotJudged, null, null,
                    [new CompilationDiagnosticResponse(
                        "bundle-calls-not-pointed", $"Its calls to the bundle's workflows could not be pointed at the copies: {failure.Message}",
                        null, null, [], null)]);
            }
        }

        return notPointed;
    }

    private static Guid MappedDeviceId(BundleImportRequest importRequest, Guid deviceId) =>
        importRequest.DeviceIdMapping?.TryGetValue(deviceId.ToString(), out var mapped) == true
            ? Guid.Parse(mapped)
            : deviceId;

    private static HashSet<string> SourceIdTexts(BundleManifest manifest) =>
        manifest.Workflows.Where(item => item.SourceId is not null)
            .Select(item => item.SourceId!.Value.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> CalleesFirst(
        BundleManifest manifest, IReadOnlyDictionary<string, WorkflowExportDto> workflows, IReadOnlyDictionary<string, Guid> sourceIdsBySlug)
    {
        var slugsBySourceId = sourceIdsBySlug.ToDictionary(pair => pair.Value, pair => pair.Key);
        var slugs = manifest.Workflows.Select(item => item.Slug).Where(workflows.ContainsKey).Concat(workflows.Keys).Distinct().ToList();
        var visited = new HashSet<string>();
        var order = new List<string>(slugs.Count);

        void Visit(string slug)
        {
            if (!visited.Add(slug))
                return;
            foreach (var callee in SubWorkflowReferences.Read(workflows[slug].DefinitionJson)
                         .Where(slugsBySourceId.ContainsKey).Select(id => slugsBySourceId[id])
                         .OrderBy(slugs.IndexOf))
                Visit(callee);
            order.Add(slug);
        }

        foreach (var slug in slugs)
            Visit(slug);
        return order;
    }

    private static async Task<BundleManifest> ReadManifestAsync(ZipArchive zipArchive, CancellationToken cancellationToken)
    {
        var manifestEntry = zipArchive.GetEntry("manifest.json")
            ?? throw new InvalidOperationException("manifest.json not found in bundle");

        var json = await ReadEntryAsync(manifestEntry, cancellationToken);

        return ParseEntry(json, "manifest.json", text => JsonSerializer.Deserialize<BundleManifest>(text, JsonSerializerOptionsDefaults.CanonicalWire))
            ?? throw new InvalidOperationException("Failed to deserialize manifest");
    }

    public static async Task<BundleImportRequest> ConvertFormRequestToBundleImportAsync(
        byte[] bundleData,
        BundleImportFormRequest formRequest,
        CancellationToken cancellationToken = default)
    {
        using var zipArchive = OpenBundle(bundleData);

        var manifest = await ReadManifestAsync(zipArchive, cancellationToken);
        ValidateManifestSlugs(manifest);
        var workflows = new Dictionary<string, WorkflowExportDto>();
        var scenes = new Dictionary<string, SceneExportDto>();

        foreach (var workflowItem in manifest.Workflows)
        {
            var workflowEntry = zipArchive.GetEntry($"workflows/{workflowItem.Slug}.json");
            if (workflowEntry != null)
            {
                var json = await ReadEntryAsync(workflowEntry, cancellationToken);
                var workflowExport = ParseEntry(json, $"workflows/{workflowItem.Slug}.json",
                    text => JsonSerializer.Deserialize<WorkflowExportDto>(text, WorkflowExportFiles.Wire));
                if (workflowExport != null)
                    workflows[workflowItem.Slug] = workflowExport;
            }
        }

        foreach (var sceneItem in manifest.Scenes)
        {
            var sceneEntry = zipArchive.GetEntry($"scenes/{sceneItem.Slug}.json");
            if (sceneEntry != null)
            {
                var json = await ReadEntryAsync(sceneEntry, cancellationToken);
                var sceneExport = ParseEntry(json, $"scenes/{sceneItem.Slug}.json",
                    text => JsonSerializer.Deserialize<SceneExportDto>(text, JsonSerializerOptionsDefaults.CanonicalWire));
                if (sceneExport != null)
                    scenes[sceneItem.Slug] = sceneExport;
            }
        }

        return new BundleImportRequest(
            Manifest: manifest,
            Workflows: workflows,
            Scenes: scenes,
            DeviceIdMapping: formRequest.DeviceIdMapping,
            RoomIdMapping: formRequest.RoomIdMapping,
            WorkflowNameOverrides: formRequest.WorkflowNameOverrides,
            SceneNameOverrides: formRequest.SceneNameOverrides,
            FolderId: formRequest.FolderId);
    }

    private static string SanitizeSlug(string name)
    {
        var slug = name.ToLower()
            .Replace(' ', '-')
            .Replace("_", "-")
            .Replace(".", "");

        slug = InvalidCharactersRegex.Replace(slug, "");
        slug = MultipleHyphensRegex.Replace(slug, "-");

        return slug.Trim('-');
    }

    private static string GetUniqueSlug(string baseSlug, HashSet<string> usedSlugs)
    {
        if (!usedSlugs.Contains(baseSlug))
            return baseSlug;

        var counter = 1;
        while (true)
        {
            var candidateSlug = $"{baseSlug}-{counter}";
            if (!usedSlugs.Contains(candidateSlug))
                return candidateSlug;
            counter++;
        }
    }

    private static ZipArchive OpenBundle(byte[] bundleData)
    {
        if (bundleData.Length > MaxBundleSizeBytes)
            throw new InvalidOperationException($"Bundle size exceeds maximum of {MaxBundleSizeBytes / 1024 / 1024} MB");

        var zipArchive = new ZipArchive(new MemoryStream(bundleData), ZipArchiveMode.Read);
        try
        {
            if (zipArchive.Entries.Count > MaxBundleFiles)
                throw new InvalidOperationException($"Bundle contains too many files (max {MaxBundleFiles})");

            ValidateZipEntryPaths(zipArchive);

            if (zipArchive.Entries.Any(e => e.Length > MaxBundleEntryBytes)
                || zipArchive.Entries.Sum(e => e.Length) > MaxBundleUncompressedBytes)
                throw new InvalidOperationException(UncompressedTooLarge);

            return zipArchive;
        }
        catch
        {
            zipArchive.Dispose();
            throw;
        }
    }

    private static readonly string UncompressedTooLarge =
        $"Bundle files exceed the uncompressed maximum of {MaxBundleEntryBytes / 1024 / 1024} MB each and {MaxBundleUncompressedBytes / 1024 / 1024} MB in all";

    private static T ParseEntry<T>(string json, string entryName, Func<string, T> parse)
    {
        try
        {
            return parse(json);
        }
        catch (JsonException malformed)
        {
            throw new InvalidOperationException($"Bundle file is not valid JSON: {entryName}", malformed);
        }
    }

    private static async Task<string> ReadEntryAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        await using var stream = await entry.OpenAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static void ValidateZipEntryPaths(ZipArchive zipArchive)
    {
        var invalidEntries = zipArchive.Entries
            .Where(e => !EntryPathValidationRegex.IsMatch(e.FullName))
            .Select(e => e.FullName)
            .ToList();

        if (invalidEntries.Count > 0)
            throw new InvalidOperationException(
                $"Bundle contains invalid file paths (must match whitelisted patterns): {string.Join(", ", invalidEntries)}");
    }

    private static void ValidateManifestSlugs(BundleManifest manifest)
    {
        var invalidWorkflowSlugs = manifest.Workflows
            .Where(w => !SlugValidationRegex.IsMatch(w.Slug))
            .Select(w => w.Slug)
            .ToList();

        var invalidSceneSlugs = manifest.Scenes
            .Where(s => !SlugValidationRegex.IsMatch(s.Slug))
            .Select(s => s.Slug)
            .ToList();

        var allInvalid = invalidWorkflowSlugs.Concat(invalidSceneSlugs).ToList();
        if (allInvalid.Count > 0)
            throw new InvalidOperationException(
                $"Bundle manifest contains invalid slugs (must be lowercase alphanumeric with hyphens): {string.Join(", ", allInvalid)}");

        var repeated = manifest.Workflows.GroupBy(w => w.Slug, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => $"workflows/{g.Key}")
            .Concat(manifest.Scenes.GroupBy(sc => sc.Slug, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => $"scenes/{g.Key}"))
            .ToList();
        if (repeated.Count > 0)
            throw new InvalidOperationException($"Bundle manifest names a file more than once: {string.Join(", ", repeated.Take(10))}");
    }

    private static string? StringProperty(JsonElement element, string propertyName) =>
        TryGetPropertyIgnoreCase(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(propertyName, out value))
                return true;

            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }
}
