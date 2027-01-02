using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Alerts.Following;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Plugins;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.Domain.Permissions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelFindings;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Scenes;

public sealed partial class SceneService(
    ReeveDbContext db,
    IConfigView<DeviceState> deviceState,
    HeldObjects held,
    IBusinessEvents events,
    ISystemClock clock,
    IDeviceService deviceService,
    IAuditWriter auditWriter,
    IObjectFindings findings,
    IDeviceModelFindingQuery modelFindingQuery,
    IServiceScopeFactory scopeFactory,
    ILogger<SceneService>? logger = null,
    IAuthorizationService? authorizationService = null,
    ICurrentUserAccessor? currentUser = null) : ISceneService, Reeve.PluginAbstractions.Automations.ISceneService
{
    private const string SceneAuditEntity = "Scene";
    internal const string SceneObjectKind = "scene";
    private const int MaxParallelDevices = 8;
    internal const string SceneNameTakenMessage = "A scene with that name already exists.";

    private const string UnknownOrUncontrolledDevice = "One or more scene actions reference a device that does not exist or that you may not control.";

    private readonly IAuthorizationService? authorizationService = authorizationService;

    private static readonly JsonSerializerOptions CanonicalValueOptions = CapabilityDescriptorSerialization.Options;

    private static readonly JsonSerializerOptions WireValueOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        List<Scene> scenes;
        if (authorizationService is not null && userId != Guid.Empty)
        {
            var filter = await authorizationService.GetAccessibleScenesFilterAsync(userId, cancellationToken);
            scenes = await db.Scenes
                .AsNoTracking()
                .Include(s => s.DeviceActions)
                .Where(filter)
                .OrderBy(s => s.Name)
                .ToListAsync(cancellationToken);
        }
        else
        {
            scenes = await db.Scenes
                .AsNoTracking()
                .Include(s => s.DeviceActions)
                .OrderBy(s => s.Name)
                .ToListAsync(cancellationToken);
            return await SummariesAsync(scenes, cancellationToken);
        }

        var existing = HeldDevices(scenes.SelectMany(s => s.DeviceActions).Select(a => a.LogicalDeviceId));
        var hidden = await DevicesHiddenFromAsync(userId, existing.Keys, cancellationToken);
        return await SummariesAsync(scenes, cancellationToken, hidden);
    }

    private async Task<IReadOnlyCollection<SceneSummaryResponse>> SummariesAsync(List<Scene> scenes, CancellationToken cancellationToken,
        IReadOnlySet<Guid>? hidden = null)
    {
        var sceneIds = scenes.Select(s => s.Id).ToArray();
        var errors = await modelFindingQuery.CountOpenErrorsByObjectAsync(SceneObjectKind, sceneIds, cancellationToken);
        var warnings = await modelFindingQuery.CountOpenWarningsByObjectAsync(SceneObjectKind, sceneIds, cancellationToken);
        var visible = scenes.ToDictionary(s => s.Id, s => s.DeviceActions.Where(a => hidden?.Contains(a.LogicalDeviceId) != true).ToList());
        var missing = await MissingReferenceReader.ForScenesAsync(held, visible.Values.SelectMany(actions => actions));
        return scenes.Select(s => new SceneSummaryResponse(
            s.Id, s.Name, s.Description, s.Icon, s.Color, s.IsEnabled, visible[s.Id].Count, s.LastActivatedAtUtc, s.CreatedAtUtc, s.UpdatedAtUtc)
        {
            ModelFindingCount = errors.GetValueOrDefault(s.Id),
            ModelWarningCount = warnings.GetValueOrDefault(s.Id),
            MissingDeviceActionCount = missing[s.Id].Count(),
            DeviceIds = [.. visible[s.Id].Select(action => action.LogicalDeviceId).Distinct()],
        }).ToArray();
    }

    public async Task<SceneResponse> GetSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default)
    {
        var scene = await db.Scenes
            .AsNoTracking()
            .Include(s => s.DeviceActions)
            .FirstOrDefaultAsync(s => s.Id == sceneId, cancellationToken)
            ?? throw new SceneNotFoundException(sceneId);
        await EnsureCanAccessSceneAsync(userId, sceneId, cancellationToken);

        var devices = HeldDevices(scene.DeviceActions.Select(a => a.LogicalDeviceId));
        return await AnswerAsync(userId, scene, devices, cancellationToken);
    }

    public async Task<SceneResponse> CreateSceneAsync(Guid userId, CreateSceneRequest request, CancellationToken cancellationToken = default)
    {
        EnsureNoNullActions(request.Actions);

        var requested = request.Actions.Select(a => a.DeviceId).ToArray();
        var devices = await ReadDevicesAsync(requested, cancellationToken);
        EnsureAllExist(requested, devices);
        await EnsureEditorControlsAsync(userId, requested, cancellationToken);

        var now = clock.UtcNow;
        var scene = new Scene(
            Guid.NewGuid(), request.Name, request.Description, request.Icon, request.Color,
            request.IsEnabled, userId, now, request.BypassExecutorPermissions);

        foreach (var actionRequest in request.Actions)
        {
            scene.AddDeviceAction(new SceneDeviceAction(
                Guid.NewGuid(), scene.Id, actionRequest.DeviceId, actionRequest.CapabilityKey,
                NormalizeCanonicalActionValueJson(actionRequest), now));
        }

        db.Scenes.Add(scene);
        await SaveSceneAsync(scene, new AuditEntry(userId, "scene.created", SceneAuditEntity, scene.Id, new { scene.Name }),
            ReferencesOf(scene, devices), cancellationToken);

        return await AnswerAsync(userId, scene, devices, cancellationToken);
    }

    public async Task EnsureCanCreateSceneAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default)
    {
        if (authorizationService is not null)
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.ScenesManage, cancellationToken);
        }

        await EnsureActionDevicesExistAsync(deviceIds, cancellationToken);
        await EnsureEditorControlsAsync(userId, deviceIds, cancellationToken);
    }

    public async Task<SceneResponse> UpdateSceneAsync(Guid userId, Guid sceneId, UpdateSceneRequest request, CancellationToken cancellationToken = default)
    {
        var seen = await ReadSceneAsync(db.Scenes.AsNoTracking(), sceneId, cancellationToken);
        await EnsureCanAccessSceneAsync(userId, sceneId, cancellationToken);
        EnsureNoNullActions(request.Actions);

        var plan = await PlanAsync(userId, seen, request, cancellationToken);
        return plan switch
        {
            { ActionsChanged: true } => await RewriteSceneAsync(userId, sceneId, request, cancellationToken),
            { DetailsChanged: true } => await RelabelSceneAsync(userId, sceneId, request, cancellationToken),
            _ => await AnswerAsync(userId, seen, plan.Devices, cancellationToken),
        };
    }

    private sealed record SceneChange(
        Dictionary<Guid, SceneDevice> Devices,
        IReadOnlySet<Guid> Hidden,
        IReadOnlyList<(Guid DeviceId, string CapabilityKey, string ValueJson)> Proposed,
        bool ActionsChanged,
        bool DetailsChanged);

    private static async Task<Scene> ReadSceneAsync(IQueryable<Scene> scenes, Guid sceneId, CancellationToken cancellationToken) =>
        await scenes.Include(s => s.DeviceActions).FirstOrDefaultAsync(s => s.Id == sceneId, cancellationToken)
            ?? throw new SceneNotFoundException(sceneId);

    private async Task<SceneChange> PlanAsync(Guid userId, Scene scene, UpdateSceneRequest request, CancellationToken cancellationToken)
    {
        var stored = scene.OrderedDeviceActions;
        var held = stored.Select(a => a.LogicalDeviceId).ToHashSet();
        var devices = await ReadDevicesAsync(held.Concat(request.Actions.Select(a => a.DeviceId)), cancellationToken);
        EnsureAllExist(request.Actions.Select(a => a.DeviceId).Where(id => !held.Contains(id)), devices);

        var hidden = await DevicesHiddenFromAsync(userId, held.Where(devices.ContainsKey), cancellationToken);
        var proposed = KeepHiddenActions(stored, request.Actions, hidden);
        return new SceneChange(devices, hidden, proposed,
            !stored.Select(Identity).SequenceEqual(proposed),
            !scene.HasDetails(request.Name, request.Description, request.Icon, request.Color,
                request.IsEnabled, request.BypassExecutorPermissions));
    }

    private async Task<SceneResponse> RewriteSceneAsync(Guid userId, Guid sceneId, UpdateSceneRequest request,
        CancellationToken cancellationToken)
    {
        Scene scene;
        SceneChange plan;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await findings.LockAsync(cancellationToken);
            scene = await ReadSceneAsync(db.Scenes, sceneId, cancellationToken);
            plan = await PlanAsync(userId, scene, request, cancellationToken);
            if (plan.ActionsChanged || plan.DetailsChanged)
            {
                var audit = await ApplyAsync(userId, scene, request, plan, cancellationToken);
                if (plan.ActionsChanged)
                {
                    ReplaceChangedActions(scene, plan.Proposed, clock.UtcNow);
                }

                await StoreAsync(scene, audit, plan.ActionsChanged ? ReferencesOf(scene, plan.Devices) : null, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
        }

        return await AnswerAsync(userId, scene, plan.Devices, cancellationToken);
    }

    private async Task<SceneResponse> RelabelSceneAsync(Guid userId, Guid sceneId, UpdateSceneRequest request,
        CancellationToken cancellationToken)
    {
        var scene = await ReadSceneAsync(db.Scenes, sceneId, cancellationToken);
        var plan = await PlanAsync(userId, scene, request, cancellationToken);
        var audit = await ApplyAsync(userId, scene, request, plan, cancellationToken);
        await SaveSceneAsync(scene, audit, null, cancellationToken);
        return await AnswerAsync(userId, scene, plan.Devices, cancellationToken);
    }

    private async Task<AuditEntry> ApplyAsync(Guid userId, Scene scene, UpdateSceneRequest request, SceneChange plan,
        CancellationToken cancellationToken)
    {
        var turnsBypassOn = request.BypassExecutorPermissions && !scene.BypassExecutorPermissions;
        var unchanged = scene.OrderedDeviceActions.Select(Identity).ToHashSet();
        await EnsureEditorControlsAsync(userId, request.Actions
            .Where(a => turnsBypassOn || !unchanged.Contains((a.DeviceId, a.CapabilityKey, NormalizeCanonicalActionValueJson(a))))
            .Select(a => a.DeviceId)
            .Concat(turnsBypassOn ? plan.Hidden : []), cancellationToken);

        var now = clock.UtcNow;
        var previousName = scene.Name;
        scene.Update(request.Name, request.Description, request.Icon, request.Color, now);
        scene.SetEnabled(request.IsEnabled, now);
        scene.SetBypassExecutorPermissions(request.BypassExecutorPermissions, now);
        if (!string.Equals(scene.Name, previousName, StringComparison.Ordinal))
        {
            events.Raise(db, new ObjectRenamed(HomeObjectKind.Scene, scene.Id));
        }

        return new AuditEntry(userId, "scene.updated", SceneAuditEntity, scene.Id, new { scene.Name });
    }

    private async Task SaveSceneAsync(Scene scene, AuditEntry audit, IReadOnlyCollection<DeviceReference>? references,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (references is not null)
        {
            await findings.LockAsync(cancellationToken);
        }

        await StoreAsync(scene, audit, references, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task StoreAsync(Scene scene, AuditEntry audit, IReadOnlyCollection<DeviceReference>? references,
        CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505", ConstraintName: "IX_scenes_Name" })
        {
            throw new DuplicateResourceException(SceneNameTakenMessage, ex);
        }

        if (references is not null)
        {
            await findings.SettleAsync([new FindingObject(SceneObjectKind, scene.Id)], references, clock.UtcNow, cancellationToken);
            await MissingReferenceNotes.NoteAsync(db, null, events, HomeObjectKind.Scene, [scene.Id], clock.UtcNow, cancellationToken);
        }

        await auditWriter.WriteAsync(audit, cancellationToken);
    }

    private static (Guid DeviceId, string CapabilityKey, string ValueJson) Identity(SceneDeviceAction action) =>
        (action.LogicalDeviceId, action.CapabilityKey, StoredCanonicalValueJson(action));

    private void ReplaceChangedActions(Scene scene, IReadOnlyList<(Guid DeviceId, string CapabilityKey, string ValueJson)> proposed,
        DateTimeOffset now)
    {
        var kept = scene.OrderedDeviceActions.GroupBy(Identity).ToDictionary(group => group.Key, group => new Queue<SceneDeviceAction>(group));
        var arranged = proposed.Select(wanted =>
        {
            if (kept.TryGetValue(wanted, out var same) && same.TryDequeue(out var action))
                return action;

            var added = new SceneDeviceAction(Guid.NewGuid(), scene.Id, wanted.DeviceId, wanted.CapabilityKey, wanted.ValueJson, now);
            db.SceneDeviceActions.Add(added);
            return added;
        }).ToArray();

        scene.ArrangeDeviceActions(arranged);
    }

    private sealed record SceneDevice(string Name, string DeviceType);

    private async Task<Dictionary<Guid, SceneDevice>> ReadDevicesAsync(IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var ids = deviceIds.Distinct().ToArray();
        return await db.LogicalDevices
            .AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => new SceneDevice(d.FriendlyName, d.DeviceType), cancellationToken);
    }

    private Dictionary<Guid, SceneDevice> HeldDevices(IEnumerable<Guid> deviceIds)
    {
        var devices = deviceState.Current.Devices;
        return deviceIds.Distinct().Where(devices.ContainsKey)
            .ToDictionary(id => id, id => new SceneDevice(devices[id].FriendlyName, devices[id].DeviceType));
    }

    private static void EnsureAllExist(IEnumerable<Guid> deviceIds, Dictionary<Guid, SceneDevice> devices)
    {
        if (!deviceIds.All(devices.ContainsKey))
        {
            throw new ArgumentException(UnknownOrUncontrolledDevice, nameof(deviceIds));
        }
    }

    private static IReadOnlyList<DeviceReference> ReferencesOf(Scene scene, Dictionary<Guid, SceneDevice> devices) =>
        SceneActionReferenceSource.Canonical(scene.DeviceActions, devices.ToDictionary(pair => pair.Key, pair => pair.Value.DeviceType));

    private async Task<SceneResponse> AnswerAsync(Guid userId, Scene scene, Dictionary<Guid, SceneDevice> devices,
        CancellationToken cancellationToken)
    {
        var referenced = scene.DeviceActions.Select(a => a.LogicalDeviceId).Where(devices.ContainsKey).Distinct().ToArray();
        var hidden = await DevicesHiddenFromAsync(userId, referenced, cancellationToken);
        var response = MapToResponse(scene, referenced.ToDictionary(id => id, id => devices[id].Name), hidden);
        var findingCount = (await modelFindingQuery.CountOpenErrorsByObjectAsync(SceneObjectKind, [scene.Id], cancellationToken)).GetValueOrDefault(scene.Id);
        var warningCount = (await modelFindingQuery.CountOpenWarningsByObjectAsync(SceneObjectKind, [scene.Id], cancellationToken)).GetValueOrDefault(scene.Id);
        return response with { ModelFindingCount = findingCount, ModelWarningCount = warningCount };
    }

    private async Task<IReadOnlySet<Guid>> DevicesHiddenFromAsync(Guid userId, IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var hidden = new HashSet<Guid>();
        if (authorizationService is null || userId == Guid.Empty)
        {
            return hidden;
        }

        var ids = deviceIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return hidden;
        }

        var accessible = await authorizationService.GetAccessibleDevicesFilterAsync(userId, cancellationToken);
        hidden.UnionWith(ids);
        hidden.ExceptWith(await db.LogicalDevices.AsNoTracking().Where(d => ids.Contains(d.Id))
            .Where(accessible).Select(d => d.Id).ToListAsync(cancellationToken));
        return hidden;
    }

    private static List<(Guid DeviceId, string CapabilityKey, string ValueJson)> KeepHiddenActions(
        IReadOnlyList<SceneDeviceAction> stored, IReadOnlyCollection<CreateSceneDeviceActionRequest> requested, IReadOnlySet<Guid> hidden)
    {
        var visible = requested
            .Where(a => !hidden.Contains(a.DeviceId))
            .Select(a => (a.DeviceId, a.CapabilityKey, NormalizeCanonicalActionValueJson(a)))
            .ToList();
        if (hidden.Count == 0)
        {
            return visible;
        }

        var merged = new List<(Guid, string, string)>(visible.Count + stored.Count);
        var next = 0;
        foreach (var action in stored)
        {
            if (hidden.Contains(action.LogicalDeviceId))
            {
                merged.Add(Identity(action));
            }
            else if (next < visible.Count)
            {
                merged.Add(visible[next++]);
            }
        }

        merged.AddRange(visible.Skip(next));
        return merged;
    }

    private static void EnsureNoNullActions(IReadOnlyCollection<CreateSceneDeviceActionRequest> actions)
    {
        if (actions.Any(a => a is null))
        {
            throw new ArgumentException("Scene actions must not contain null entries.", nameof(actions));
        }
    }

    private async Task EnsureActionDevicesExistAsync(IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var distinctIds = deviceIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return;
        }

        var existingCount = await db.LogicalDevices
            .AsNoTracking()
            .CountAsync(d => distinctIds.Contains(d.Id), cancellationToken);
        if (existingCount != distinctIds.Length)
        {
            throw new ArgumentException(UnknownOrUncontrolledDevice, nameof(deviceIds));
        }
    }

    private async Task EnsureEditorControlsAsync(Guid userId, IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var distinctIds = deviceIds.Distinct().ToArray();
        if (authorizationService is null || userId == Guid.Empty || distinctIds.Length == 0)
        {
            return;
        }

        if (currentUser?.Principal is { } principal
            && !distinctIds.All((await authorizationService.FilterDevicesWithinPatScopeAsync(principal, distinctIds, cancellationToken)).Contains))
        {
            throw new ArgumentException(UnknownOrUncontrolledDevice, nameof(deviceIds));
        }

        foreach (var deviceId in distinctIds)
        {
            if (!(await authorizationService.GetEffectiveDeviceAccessAsync(userId, deviceId, cancellationToken)).CanControl)
            {
                throw new ArgumentException(UnknownOrUncontrolledDevice, nameof(deviceIds));
            }
        }
    }

    private async Task EnsureCanAccessSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken)
    {
        if (authorizationService is not null && userId != Guid.Empty &&
            !await authorizationService.CanAccessSceneAsync(userId, sceneId, cancellationToken))
        {
            throw new SceneNotFoundException(sceneId);
        }
    }

    public async Task DeleteSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default)
    {
        var scene = await db.Scenes
            .FirstOrDefaultAsync(s => s.Id == sceneId, cancellationToken)
            ?? throw new SceneNotFoundException(sceneId);
        await EnsureCanAccessSceneAsync(userId, sceneId, cancellationToken);

        db.Scenes.Remove(scene);
        events.Raise(db, new ObjectRemoved(HomeObjectKind.Scene, [scene.Id]));
        await SaveSceneAsync(scene, new AuditEntry(userId, "scene.deleted", SceneAuditEntity, scene.Id, new { scene.Name }),
            [], cancellationToken);
    }

    public async Task<SceneActivationResult> ActivateSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default)
    {
        var scene = await db.Scenes
            .Include(s => s.DeviceActions)
            .FirstOrDefaultAsync(s => s.Id == sceneId, cancellationToken)
            ?? throw new SceneNotFoundException(sceneId);

        if (authorizationService is not null && userId != Guid.Empty &&
            !await authorizationService.CanAccessSceneAsync(userId, sceneId, cancellationToken))
        {
            throw new SceneAccessDeniedException(sceneId);
        }

        if (!scene.IsEnabled)
        {
            return new SceneActivationResult(0, []);
        }

        var now = clock.UtcNow;
        scene.MarkActivated(now);
        await db.SaveChangesAsync(cancellationToken);

        var effectiveUserId = userId == Guid.Empty ? scene.CreatedByUserId : userId;

        var actionsByDevice = scene.OrderedDeviceActions.GroupBy(a => a.LogicalDeviceId).ToList();
        var deviceIds = actionsByDevice.Select(g => g.Key).ToList();

        var devices = await db.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
                .ThenInclude(source => source.CurrentState)
            .Where(d => deviceIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, cancellationToken);

        var plans = actionsByDevice
            .Select(group => BuildDevicePlan(scene.Id, group.Key, group, devices.GetValueOrDefault(group.Key)))
            .ToList();

        var bypass = scene.BypassExecutorPermissions;
        var dispatchable = plans.Where(p => p.Values.Count > 0).ToList();
        var outcomes = await SceneDeviceFanOut.RunAsync(
            dispatchable,
            MaxParallelDevices,
            (plan, ct) => DispatchDeviceAsync(scene.Id, effectiveUserId, bypass, plan, ct),
            cancellationToken);

        var outcomeByDevice = dispatchable.Zip(outcomes).ToDictionary(pair => pair.First.DeviceId, pair => pair.Second);
        var skippedActions = new List<SkippedSceneAction>();
        foreach (var plan in plans)
        {
            skippedActions.AddRange(plan.ParseSkips);
            if (outcomeByDevice.TryGetValue(plan.DeviceId, out var outcome))
            {
                skippedActions.AddRange(outcome.Skipped);
            }
        }

        return new SceneActivationResult(outcomes.Sum(o => o.Dispatched), skippedActions);
    }

    private DevicePlan BuildDevicePlan(
        Guid sceneId,
        Guid deviceId,
        IEnumerable<SceneDeviceAction> actions,
        LogicalDevice? device)
    {
        var values = new List<(SceneDeviceAction Action, DeviceCommandValue Value)>();
        var parseSkips = new List<SkippedSceneAction>();
        foreach (var action in actions)
        {
            if (TryBuildCanonicalValue(action, out var value))
            {
                values.Add((action, value));
            }
            else
            {
                logger?.LogWarning(
                    "Scene {SceneId} action {ActionId} for device {DeviceId} has an unparseable canonical value (key '{Key}'); skipping it.",
                    sceneId, action.Id, deviceId, action.CapabilityKey);
                parseSkips.Add(new SkippedSceneAction(
                    deviceId, action.CapabilityKey, SkippedSceneActionReason.UnparseableValue,
                    "The stored canonical value is missing, malformed, or has no value for its kind."));
            }
        }

        var deviceType = Enum.TryParse<CanonicalDeviceType>(device?.DeviceType, ignoreCase: true, out var parsed)
            ? parsed
            : CanonicalDeviceType.Unknown;
        return new DevicePlan(deviceId, device, deviceType, values, parseSkips);
    }

    private async Task<DeviceBranchOutcome> DispatchDeviceAsync(
        Guid sceneId, Guid effectiveUserId, bool bypass, DevicePlan plan, CancellationToken cancellationToken)
    {
        var deviceId = plan.DeviceId;
        var actionsWithValues = plan.Values.ToList();
        var skipped = new List<SkippedSceneAction>();
        var dispatched = 0;

        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;

        try
        {
            var device = plan.Device ?? throw new DeviceNotFoundException(deviceId);
            var refused = await services.GetRequiredService<ICommandAssignmentPreflight>().FindRefusedAssignmentsAsync(
                bypass ? null : effectiveUserId,
                device,
                new CanonicalDeviceCommandRequest(plan.DeviceType, actionsWithValues.Select(a => a.Value).ToList()),
                cancellationToken);
            foreach (var refusal in refused)
            {
                var refusedAction = actionsWithValues[refusal.Index].Action;
                logger?.LogWarning(
                    "Scene {SceneId} action {ActionId} for device {DeviceId} was refused ({Code}): {Reason}; the other actions continue.",
                    sceneId, refusedAction.Id, deviceId, refusal.Code, refusal.Message);
                skipped.Add(new SkippedSceneAction(
                    deviceId, refusedAction.CapabilityKey, SkippedSceneActionReason.ValidationRejected, refusal.Message, refusal.Code));
            }

            var refusedIndexes = refused.Select(r => r.Index).ToHashSet();
            actionsWithValues = actionsWithValues.Where((_, index) => !refusedIndexes.Contains(index)).ToList();
            if (actionsWithValues.Count == 0)
            {
                return new DeviceBranchOutcome(0, skipped);
            }

            var request = new CanonicalDeviceCommandRequest(plan.DeviceType, actionsWithValues.Select(a => a.Value).ToList());

            var response = bypass
                ? await services.GetRequiredService<IPrivilegedDeviceCommandDispatcher>()
                    .SendCanonicalCommandBypassingAccessAsync(effectiveUserId, deviceId, request, cancellationToken)
                : await services.GetRequiredService<IDeviceService>()
                    .SendCanonicalCommandAsync(effectiveUserId, deviceId, request, cancellationToken);

            if (IsFailed(response))
            {
                logger?.LogWarning(
                    "Scene {SceneId} activation: canonical command to device {DeviceId} was not carried out ({Reason}); continuing with remaining devices.",
                    sceneId, deviceId, response.FailureReason);
                foreach (var (action, _) in actionsWithValues)
                {
                    skipped.Add(new SkippedSceneAction(
                        deviceId, action.CapabilityKey, SkippedSceneActionReason.CommandFailed,
                        response.FailureReason ?? "The plugin did not carry out the command."));
                }
            }
            else
            {
                dispatched = actionsWithValues.Count;
            }
        }
        catch (Exception ex) when (
            ex is InvalidDeviceCommandException
                or TypedCommandsNotSupportedException
                or DeviceNotFoundException
                or DeviceAccessDeniedException
                or DeviceCommandTimeoutException)
        {
            RecordDispatchFailure(ex, sceneId, deviceId, actionsWithValues, skipped);
        }

        return new DeviceBranchOutcome(dispatched, skipped);
    }

    private void RecordDispatchFailure(
        Exception ex, Guid sceneId, Guid deviceId,
        List<(SceneDeviceAction Action, DeviceCommandValue Value)> actionsWithValues, List<SkippedSceneAction> skipped)
    {
        if (ex is DeviceNotFoundException)
        {
            if (logger is not null)
            {
                LogRemovedDeviceSkipped(logger, sceneId, deviceId);
            }
        }
        else
        {
            logger?.LogWarning(
                ex,
                "Scene {SceneId} activation: canonical command to device {DeviceId} failed ({Reason}); continuing with remaining devices.",
                sceneId, deviceId, ex.Message);
        }

        var reason = ex switch
        {
            DeviceOfflineCommandException => SkippedSceneActionReason.DeviceOffline,
            InvalidDeviceCommandException => SkippedSceneActionReason.ValidationRejected,
            TypedCommandsNotSupportedException => SkippedSceneActionReason.TypedCommandsNotSupported,
            DeviceNotFoundException => SkippedSceneActionReason.DeviceNotFound,
            DeviceAccessDeniedException => SkippedSceneActionReason.DeviceAccessDenied,
            DeviceCommandTimeoutException => SkippedSceneActionReason.DeviceTimeout,
            _ => SkippedSceneActionReason.ValidationRejected,
        };

        var batchCode = (ex as InvalidDeviceCommandException)?.Code;
        foreach (var (action, _) in actionsWithValues)
        {
            skipped.Add(new SkippedSceneAction(deviceId, action.CapabilityKey, reason, ex.Message, batchCode));
        }
    }

    private static bool IsFailed(DeviceCommandResponse response) =>
        string.Equals(response.Status, nameof(CommandExecutionStatus.Failed), StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scene {SceneId} activation skipped removed device {DeviceId}.")]
    private static partial void LogRemovedDeviceSkipped(ILogger logger, Guid sceneId, Guid deviceId);

    private sealed record DevicePlan(
        Guid DeviceId,
        LogicalDevice? Device,
        CanonicalDeviceType DeviceType,
        IReadOnlyList<(SceneDeviceAction Action, DeviceCommandValue Value)> Values,
        IReadOnlyList<SkippedSceneAction> ParseSkips);

    private sealed record DeviceBranchOutcome(int Dispatched, IReadOnlyList<SkippedSceneAction> Skipped);

    private static string NormalizeCanonicalActionValueJson(CreateSceneDeviceActionRequest actionRequest)
    {
        if (string.IsNullOrWhiteSpace(actionRequest.TargetValueJson))
        {
            throw new ArgumentException($"Scene action for capability '{actionRequest.CapabilityKey}' is missing a canonical value.", nameof(actionRequest));
        }

        DeviceCommandValue? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<DeviceCommandValue>(actionRequest.TargetValueJson, CanonicalValueOptions);
        }
        catch (JsonException)
        {
            throw new ArgumentException($"Scene action for capability '{actionRequest.CapabilityKey}' has a malformed canonical value.", nameof(actionRequest));
        }

        if (parsed is null)
        {
            throw new ArgumentException($"Scene action for capability '{actionRequest.CapabilityKey}' has a null canonical value.", nameof(actionRequest));
        }

        var value = parsed with { Key = actionRequest.CapabilityKey };

        if (!HasKindConsistentValue(value))
        {
            throw new ArgumentException($"Scene action for capability '{value.Key}' has no value for kind {value.Kind}.", nameof(actionRequest));
        }

        return JsonSerializer.Serialize(value, CanonicalValueOptions);
    }

    private static bool HasKindConsistentValue(DeviceCommandValue value) => value.Kind switch
    {
        CapabilityKind.Toggle => value.BoolValue is not null,
        CapabilityKind.Enum => !string.IsNullOrEmpty(value.TokenValue),
        CapabilityKind.Number => value.NumberValue is not null,
        CapabilityKind.Text => value.TextValue is not null,
        CapabilityKind.OpenEnum => value.TextValue is not null,
        CapabilityKind.TokenSet => value.TokensValue is not null && value.TokensValue.All(t => t is not null),
        CapabilityKind.Color => value.ColorValue is not null,
        _ => false,
    };

    private static bool TryBuildCanonicalValue(SceneDeviceAction action, out DeviceCommandValue value)
    {
        value = null!;
        if (string.IsNullOrWhiteSpace(action.TargetValueJson))
        {
            return false;
        }

        DeviceCommandValue? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<DeviceCommandValue>(action.TargetValueJson, CanonicalValueOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (parsed is null)
        {
            return false;
        }

        value = parsed with { Key = action.CapabilityKey };
        return true;
    }

    public async Task SetSceneEnabledAsync(Guid userId, Guid sceneId, bool enabled, CancellationToken cancellationToken = default)
    {
        var scene = await db.Scenes
            .FirstOrDefaultAsync(s => s.Id == sceneId, cancellationToken)
            ?? throw new SceneNotFoundException(sceneId);
        await EnsureCanAccessSceneAsync(userId, sceneId, cancellationToken);
        if (scene.IsEnabled == enabled)
        {
            return;
        }

        scene.SetEnabled(enabled, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<SceneDefinitionResponse> GenerateSceneDefinitionFromCurrentStateAsync(Guid userId, SceneDefinitionRequest request, CancellationToken cancellationToken = default)
    {
        if (request.LogicalDeviceIds == null || request.LogicalDeviceIds.Count == 0)
            throw new ArgumentException("At least one device ID is required.");

        var actions = new List<CreateSceneDeviceActionRequest>();
        foreach (var deviceId in request.LogicalDeviceIds)
        {
            actions.AddRange(await FetchDeviceActionsAsync(userId, deviceId, cancellationToken));
        }

        return new SceneDefinitionResponse(actions);
    }

    private async Task<IEnumerable<CreateSceneDeviceActionRequest>> FetchDeviceActionsAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        try
        {
            var device = await deviceService.GetTypedDeviceAsync(userId, deviceId, cancellationToken);

            if (device.AvailabilityDescriptor is null || device.CanonicalState is null)
                return [];

            var controllableKeys = device.AvailabilityDescriptor.Capabilities
                .Where(IsCapturable)
                .SelectMany(c => c.Kind == CapabilityKind.Channel
                    ? device.CanonicalState.Keys.Where(k => IsChannelMemberOf(k, c.Key) && IsCapturableChannelMember(c, k))
                    : [c.Key]);

            var actions = new List<CreateSceneDeviceActionRequest>();
            foreach (var key in controllableKeys)
            {
                if (!device.CanonicalState.TryGetValue(key, out var stateValue) || stateValue is null)
                {
                    continue;
                }

                if (!IsRestingValue(key, stateValue))
                {
                    continue;
                }

                if (TryBuildCommandValueFromState(key, stateValue, out var commandValue))
                {
                    var json = JsonSerializer.Serialize(commandValue, WireValueOptions);
                    actions.Add(new CreateSceneDeviceActionRequest(deviceId, key, json));
                }
            }

            var capturedKeys = actions.Select(a => a.CapabilityKey).ToHashSet(StringComparer.Ordinal);
            return actions.Where(a => !IsSuperseded(a.CapabilityKey, capturedKeys)).ToList();
        }
        catch (Reeve.Application.Devices.DeviceNotFoundException)
        {
            return [];
        }
        catch (Reeve.Application.Devices.DeviceAccessDeniedException)
        {
            return [];
        }
    }

    private static readonly HashSet<string> BoostKeys = new(StringComparer.Ordinal) { "waterheater.boost", "waterheater.boostDuration" };

    private static bool IsCapturable(CapabilityAvailability capability) =>
        capability.Controllable
        && !BoostKeys.Contains(capability.Key)
        && CanonicalCapabilityRoles.Resolve(capability.Key, capability.Controllable) == CapabilityRole.Control;

    private static bool IsRestingValue(string key, CanonicalCapabilityStateValue state) =>
        !CanonicalCapabilityRoles.TryGetDescriptor(key, out var descriptor)
        || !descriptor.IsCommand
        || (state.Text is { } token && descriptor.RestingTokens?.Contains(token, StringComparer.Ordinal) == true);

    private static bool IsSuperseded(string key, IReadOnlySet<string> capturedKeys) =>
        CanonicalCapabilityRoles.TryGetDescriptor(key, out var descriptor)
        && descriptor.SupersededBy is { } supersededBy
        && capturedKeys.Contains(supersededBy);

    internal static bool IsChannelMemberOf(string key, string channelListKey)
    {
        return ChannelMemberKeys.TryParse(key, out var root, out _, out _) &&
               channelListKey == root + ".channels";
    }

    private static bool IsCapturableChannelMember(CapabilityAvailability channels, string key) =>
        ChannelMemberKeys.TryParse(key, out _, out var number, out var member)
        && ChannelMemberDeclarations.IsControllable(channels, number, member)
        && CanonicalCapabilityRoles.Resolve(key, controllable: true) == CapabilityRole.Control;

    private static bool TryBuildCommandValueFromState(string key, CanonicalCapabilityStateValue state, out DeviceCommandValue value)
    {
        switch (state.Kind)
        {
            case CapabilityKind.Toggle when state.Toggle is bool toggle:
                value = DeviceCommandValue.Toggle(key, toggle);
                return true;
            case CapabilityKind.Number when state.Number is double number:
                value = DeviceCommandValue.Number(key, number);
                return true;
            case CapabilityKind.Enum when !string.IsNullOrEmpty(state.Text):
                value = DeviceCommandValue.Enum(key, state.Text);
                return true;
            case CapabilityKind.Text when state.Text is not null:
                value = DeviceCommandValue.Text(key, state.Text);
                return true;
            case CapabilityKind.OpenEnum when state.Text is not null:
                value = DeviceCommandValue.OpenEnum(key, state.Text);
                return true;
            case CapabilityKind.TokenSet when state.Tokens is not null:
                value = DeviceCommandValue.TokenSet(key, state.Tokens);
                return true;
            case CapabilityKind.Color when state.Color is not null:
                value = DeviceCommandValue.Color(key, state.Color);
                return true;
            default:
                value = null!;
                return false;
        }
    }

    private static SceneResponse MapToResponse(Scene s, IDictionary<Guid, string> deviceFriendlyNames, IReadOnlySet<Guid> hiddenDevices) => new(
        s.Id, s.Name, s.Description, s.Icon, s.Color, s.IsEnabled, s.BypassExecutorPermissions, s.LastActivatedAtUtc, s.CreatedAtUtc, s.UpdatedAtUtc,
        s.OrderedDeviceActions.Where(a => !hiddenDevices.Contains(a.LogicalDeviceId)).Select(a => new SceneDeviceActionResponse(
            a.Id, a.SceneId, a.LogicalDeviceId,
            deviceFriendlyNames.TryGetValue(a.LogicalDeviceId, out var friendlyName) ? friendlyName : null,
            a.CapabilityKey, ToWireActionValueJson(a), a.CreatedAtUtc)
        {
            DeviceMissing = !deviceFriendlyNames.ContainsKey(a.LogicalDeviceId),
        }).ToArray());

    private static string StoredCanonicalValueJson(SceneDeviceAction action) =>
        TryBuildCanonicalValue(action, out var value)
            ? JsonSerializer.Serialize(value, CanonicalValueOptions)
            : action.TargetValueJson;

    private static string ToWireActionValueJson(SceneDeviceAction action) =>
        TryBuildCanonicalValue(action, out var value)
            ? JsonSerializer.Serialize(value, WireValueOptions)
            : action.TargetValueJson;

    async Task<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>> Reeve.PluginAbstractions.Automations.ISceneService.GetScenesAsync(CancellationToken cancellationToken)
    {
        var scenes = await db.Scenes
            .AsNoTracking()
            .Include(s => s.DeviceActions)
            .Where(s => s.IsEnabled)
            .OrderBy(s => s.Name)
            .ToListAsync(cancellationToken);

        return (await SummariesAsync(scenes, cancellationToken)).ToRecords();
    }

    async Task Reeve.PluginAbstractions.Automations.ISceneService.ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken)
    {
        await ActivateSceneAsync(Guid.Empty, sceneId, cancellationToken);
    }
}
