using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Household;
using Reeve.Contracts.Scenes;

namespace Reeve.Application.Plugins;

public static class PluginFacadeRecordMapper
{
    public static IReadOnlyCollection<DeviceSummary> ToRecords(this IEnumerable<TypedDeviceSummaryResponse> devices) =>
        [.. devices.Select(ToRecord)];

    public static IReadOnlyCollection<DeviceDetail> ToRecords(this IEnumerable<TypedDeviceDetailResponse> devices) =>
        [.. devices.Select(ToRecord)];

    public static IReadOnlyCollection<DeviceUnmappedProperty> ToRecords(this IEnumerable<UnmappedPropertyResponse> properties) =>
        [.. properties.Select(ToRecord)];

    public static IReadOnlyCollection<SceneSummary> ToRecords(this IEnumerable<SceneSummaryResponse> scenes) =>
        [.. scenes.Select(ToRecord)];

    public static IReadOnlyCollection<Room> ToRecords(this IEnumerable<RoomResponse> rooms) =>
        [.. rooms.Select(ToRecord)];

    public static IReadOnlyCollection<TriggerType> ToRecords(this IEnumerable<TriggerTypeResponse> triggerTypes) =>
        [.. triggerTypes.Select(ToRecord)];

    public static IReadOnlyList<WorkflowCompilationDiagnostic> ToRecords(this IEnumerable<CompilationDiagnosticResponse> diagnostics) =>
        [.. diagnostics.Select(ToRecord)];

    public static IReadOnlyCollection<ExpressionSchemaNode> ToRecords(this IEnumerable<ExpressionContextSchemaNode> nodes) =>
        [.. nodes.Select(ToRecord)];

    public static DeviceSummary ToRecord(TypedDeviceSummaryResponse device) => new()
    {
        Id = device.Id,
        SourceId = device.SourceId,
        FriendlyName = device.FriendlyName,
        DeviceType = device.DeviceType,
        Availability = device.Availability,
        RoomId = device.RoomId,
        RoomName = device.RoomName,
        CategoryId = device.CategoryId,
        CategoryKey = device.CategoryKey,
        CategoryName = device.CategoryName,
        CapturedAtUtc = device.CapturedAtUtc,
        LastSeenAtUtc = device.LastSeenAtUtc,
        Freshness = device.Freshness,
        IsControllable = device.IsControllable,
        EffectiveAccess = ToRecord(device.EffectiveAccess),
        UnmappedProperties = [.. device.UnmappedProperties.Select(ToRecord)],
        Capabilities = device.Capabilities?.Select(ToRecord).ToArray(),
        AvailabilityDescriptor = device.AvailabilityDescriptor,
        CanonicalState = device.CanonicalState,
        PluginTypeId = device.PluginTypeId,
        PluginDisplayName = device.PluginDisplayName,
        LocationSubject = device.LocationSubject,
        Silent = device.Silent,
        RetiredAtUtc = device.RetiredAtUtc,
        ReplacedByDeviceId = device.ReplacedByDeviceId,
        ReplacedByFriendlyName = device.ReplacedByFriendlyName,
        ReplacementRemoved = device.ReplacementRemoved,
        ExcludeFromAverageTemperature = device.ExcludeFromAverageTemperature,
        LastEvent = device.LastEvent is { } lastEvent ? ToRecord(lastEvent) : null,
    };

    public static DeviceDetail ToRecord(TypedDeviceDetailResponse device) => new()
    {
        Id = device.Id,
        SourceId = device.SourceId,
        FriendlyName = device.FriendlyName,
        DeviceType = device.DeviceType,
        Availability = device.Availability,
        RoomId = device.RoomId,
        RoomName = device.RoomName,
        CategoryId = device.CategoryId,
        CategoryKey = device.CategoryKey,
        CategoryName = device.CategoryName,
        CapturedAtUtc = device.CapturedAtUtc,
        LastSeenAtUtc = device.LastSeenAtUtc,
        Freshness = device.Freshness,
        State = device.State,
        IsControllable = device.IsControllable,
        Capabilities = [.. device.Capabilities.Select(ToRecord)],
        EffectiveAccess = ToRecord(device.EffectiveAccess),
        UnmappedProperties = [.. device.UnmappedProperties.Select(ToRecord)],
        RecentCommands = [.. device.RecentCommands.Select(ToRecord)],
        AvailabilityDescriptor = device.AvailabilityDescriptor,
        CanonicalState = device.CanonicalState,
        PluginTypeId = device.PluginTypeId,
        PluginDisplayName = device.PluginDisplayName,
        LocationSubject = device.LocationSubject,
        FreshnessTtlSecondsOverride = device.FreshnessTtlSecondsOverride,
        FreshnessTtlSecondsEffective = device.FreshnessTtlSecondsEffective,
        RetiredAtUtc = device.RetiredAtUtc,
        ReplacedByDeviceId = device.ReplacedByDeviceId,
        ReplacedByFriendlyName = device.ReplacedByFriendlyName,
        ReplacementRemoved = device.ReplacementRemoved,
        ExcludeFromAverageTemperature = device.ExcludeFromAverageTemperature,
    };

    public static DeviceLastEvent ToRecord(DeviceLastEventResponse lastEvent) => new()
    {
        OccurredAtUtc = lastEvent.OccurredAtUtc,
        ButtonIndex = lastEvent.ButtonIndex,
    };

    public static Contracts.Devices.DeviceCapability ToRecord(DeviceCapabilityResponse capability) => new()
    {
        CapabilityKey = capability.CapabilityKey,
        DisplayName = capability.DisplayName,
        FriendlyName = capability.FriendlyName,
        IsControllable = capability.IsControllable,
        Unit = capability.Unit,
        AllowedValues = capability.AllowedValues,
    };

    public static Contracts.Devices.EffectiveDeviceAccess ToRecord(EffectiveDeviceAccessResponse access) => new()
    {
        DeviceId = access.DeviceId,
        CanView = access.CanView,
        CanControl = access.CanControl,
        ResolutionSource = access.ResolutionSource,
        OverrideMode = access.OverrideMode,
        IsTimeRestricted = access.IsTimeRestricted,
        IsWithinAllowedWindow = access.IsWithinAllowedWindow,
    };

    public static DeviceUnmappedProperty ToRecord(UnmappedPropertyResponse property) => new()
    {
        Key = property.Key,
        DisplayName = property.DisplayName,
        ValueType = property.ValueType,
        CurrentValue = property.CurrentValue,
        AllowedValues = property.AllowedValues,
        MinValue = property.MinValue,
        MaxValue = property.MaxValue,
        IsReadOnly = property.IsReadOnly,
        Unit = property.Unit,
        Description = property.Description,
    };

    public static DeviceCommandLogEntry ToRecord(DeviceCommandLogResponse entry) => new()
    {
        Id = entry.Id,
        CommandName = entry.CommandName,
        Status = entry.Status,
        PayloadJson = entry.PayloadJson,
        FailureReason = entry.FailureReason,
        CreatedAtUtc = entry.CreatedAtUtc,
        CompletedAtUtc = entry.CompletedAtUtc,
    };

    public static DeviceCommandResult ToRecord(DeviceCommandResponse command) => new()
    {
        CommandLogId = command.CommandLogId,
        DeviceId = command.DeviceId,
        CommandName = command.CommandName,
        Status = command.Status,
        FailureReason = command.FailureReason,
        CreatedAtUtc = command.CreatedAtUtc,
        CompletedAtUtc = command.CompletedAtUtc,
    };

    public static DeviceHistory ToRecord(DeviceHistoryResponse history) => new()
    {
        DeviceId = history.DeviceId,
        FromUtc = history.FromUtc,
        ToUtc = history.ToUtc,
        Telemetry = [.. history.Telemetry.Select(ToRecord)],
        StateEvents = [.. history.StateEvents.Select(ToRecord)],
    };

    public static DeviceTelemetrySample ToRecord(DeviceTelemetrySampleResponse sample) => new()
    {
        Id = sample.Id,
        RecordedAtUtc = sample.RecordedAtUtc,
        MetricName = sample.MetricName,
        NumericValue = sample.NumericValue,
        TextValue = sample.TextValue,
        BoolValue = sample.BoolValue,
        Unit = sample.Unit,
        Quality = sample.Quality,
    };

    public static Contracts.Devices.DeviceStateEvent ToRecord(DeviceStateEventResponse stateEvent) => new()
    {
        Id = stateEvent.Id,
        OccurredAtUtc = stateEvent.OccurredAtUtc,
        StateProperty = stateEvent.StateProperty,
        PreviousValue = stateEvent.PreviousValue,
        NewValue = stateEvent.NewValue,
        EventSource = stateEvent.EventSource,
    };

    public static SceneSummary ToRecord(SceneSummaryResponse scene) => new()
    {
        Id = scene.Id,
        Name = scene.Name,
        Description = scene.Description,
        IsEnabled = scene.IsEnabled,
        ActionCount = scene.ActionCount,
        LastActivatedAtUtc = scene.LastActivatedAtUtc,
        CreatedAtUtc = scene.CreatedAtUtc,
        UpdatedAtUtc = scene.UpdatedAtUtc,
        ModelFindingCount = scene.ModelFindingCount,
        ModelWarningCount = scene.ModelWarningCount,
        MissingDeviceActionCount = scene.MissingDeviceActionCount,
    };

    public static SceneDetail ToRecord(SceneResponse scene) => new()
    {
        Id = scene.Id,
        Name = scene.Name,
        Description = scene.Description,
        IsEnabled = scene.IsEnabled,
        BypassExecutorPermissions = scene.BypassExecutorPermissions,
        LastActivatedAtUtc = scene.LastActivatedAtUtc,
        CreatedAtUtc = scene.CreatedAtUtc,
        UpdatedAtUtc = scene.UpdatedAtUtc,
        Actions = [.. scene.Actions.Select(ToRecord)],
        ModelFindingCount = scene.ModelFindingCount,
        ModelWarningCount = scene.ModelWarningCount,
    };

    public static SceneAction ToRecord(SceneDeviceActionResponse action) => new()
    {
        Id = action.Id,
        SceneId = action.SceneId,
        DeviceId = action.DeviceId,
        DeviceFriendlyName = action.DeviceFriendlyName,
        CapabilityKey = action.CapabilityKey,
        TargetValueJson = action.TargetValueJson,
        CreatedAtUtc = action.CreatedAtUtc,
        DeviceMissing = action.DeviceMissing,
    };

    public static SceneActivation ToRecord(SceneActivationResult activation) => new()
    {
        DispatchedActionCount = activation.DispatchedActionCount,
        SkippedActions = [.. activation.SkippedActions.Select(ToRecord)],
    };

    public static SceneActionSkip ToRecord(SkippedSceneAction skip) => new()
    {
        DeviceId = skip.DeviceId,
        CapabilityKey = skip.CapabilityKey,
        Reason = Enum.Parse<SceneActionSkipReason>(skip.Reason.ToString()),
        Detail = skip.Detail,
        Code = skip.Code,
    };

    public static Room ToRecord(RoomResponse room) => new()
    {
        Id = room.Id,
        Name = room.Name,
        DeviceCount = room.DeviceCount,
        UtilityMeterCount = room.UtilityMeterCount,
    };

    public static Home ToRecord(HomeResponse home) => new()
    {
        Id = home.Id,
        Name = home.Name,
        Latitude = home.Latitude,
        Longitude = home.Longitude,
        RadiusMeters = home.RadiusMeters,
        TimeZoneId = home.TimeZoneId,
        CreatedAtUtc = home.CreatedAtUtc,
        Locale = home.Locale,
        Currency = home.Currency,
        BabyMonitorEnabled = home.BabyMonitorEnabled,
        HasLocation = home.HasLocation,
    };

    public static WorkflowCreateResult ToRecord(CreateWorkflowResponse response) => new()
    {
        Workflow = response.Workflow,
        Outcome = ToRecord(response.Outcome),
        VersionId = response.VersionId,
        VersionNumber = response.VersionNumber,
        Diagnostics = [.. response.Diagnostics.Select(ToRecord)],
        DroppedSecrets = [.. response.DroppedSecrets.Select(ToRecord)],
    };

    public static WorkflowUpdateResult ToRecord(UpdateWorkflowResponse response) => new()
    {
        Workflow = response.Workflow,
        Cascade = response.Cascade is { } cascade ? ToRecord(cascade) : null,
        Outcome = ToRecord(response.Outcome),
        VersionId = response.VersionId,
        VersionNumber = response.VersionNumber,
        Diagnostics = [.. response.Diagnostics.Select(ToRecord)],
    };

    public static WorkflowSaveStatus ToRecord(WorkflowSaveOutcome outcome) =>
        Enum.Parse<WorkflowSaveStatus>(outcome.ToString());

    public static DroppedWorkflowSecret ToRecord(DroppedWorkflowSecretResponse secret) => new()
    {
        CanvasPath = secret.CanvasPath,
        NodeId = secret.NodeId,
        Input = secret.Input,
        Key = secret.Key,
        EdgeId = secret.EdgeId,
        Reason = secret.Reason,
    };

    public static WorkflowCompilationDiagnostic ToRecord(CompilationDiagnosticResponse diagnostic) => new()
    {
        RuleId = diagnostic.RuleId,
        Message = diagnostic.Message,
        NodeId = diagnostic.NodeId,
        PortName = diagnostic.PortName,
        CanvasPath = [.. diagnostic.CanvasPath.Select(ToRecord)],
        BlockSource = diagnostic.BlockSource,
    };

    public static WorkflowCanvasPathSegment ToRecord(CanvasPathSegmentResponse segment) => new()
    {
        NodeId = segment.NodeId,
        BranchName = segment.BranchName,
    };

    public static CascadeValidation ToRecord(CascadeValidationResult cascade) => new()
    {
        HasErrors = cascade.HasErrors,
        DisabledAutomations = [.. cascade.DisabledAutomations.Select(ToRecord)],
    };

    public static Contracts.Automations.DisabledAutomation ToRecord(DisabledAutomationInfo automation) => new()
    {
        AutomationId = automation.AutomationId,
        AutomationName = automation.AutomationName,
        Reason = automation.Reason,
    };

    public static WorkflowImportRequirements ToRecord(WorkflowImportValidationResult requirements) => new()
    {
        MissingBlockTypeIds = requirements.MissingBlockTypeIds,
        DeviceReferenceIds = requirements.DeviceReferenceIds,
        RoomReferenceIds = requirements.RoomReferenceIds,
        MissingWorkflowIds = requirements.MissingWorkflowIds,
    };

    public static TriggerType ToRecord(TriggerTypeResponse triggerType) => new()
    {
        TriggerTypeId = triggerType.TriggerTypeId,
        DisplayName = triggerType.DisplayName,
        Description = triggerType.Description,
        ConfigurationSchema = [.. triggerType.ConfigurationSchema.Select(ToRecord)],
    };

    public static TriggerConfigField ToRecord(PluginConfigFieldResponse field) => new()
    {
        Name = field.Name,
        Label = field.Label,
        Type = field.Type,
        Required = field.Required,
        Sensitive = field.Sensitive,
        DefaultValue = field.DefaultValue,
        Description = field.Description,
        Options = field.Options?.Select(ToRecord).ToArray(),
    };

    public static TriggerConfigFieldOption ToRecord(PluginConfigFieldOptionResponse option) => new()
    {
        Value = option.Value,
        Label = option.Label,
    };

    public static ExpressionSchemaNode ToRecord(ExpressionContextSchemaNode node) => new()
    {
        Name = node.Name,
        Type = node.Type,
        Children = node.Children?.Select(ToRecord).ToArray(),
        Description = node.Description,
    };

    public static DeviceHistoryQuery ToDto(DeviceHistoryFilter filter) => new()
    {
        MetricName = filter.MetricName,
        FromUtc = filter.FromUtc,
        ToUtc = filter.ToUtc,
        Limit = filter.Limit,
    };

    public static CreateWorkflowRequest ToDto(NewWorkflow workflow) => new(
        workflow.Name,
        workflow.Description,
        workflow.DefinitionJson,
        workflow.InputParametersJson,
        workflow.OutputParametersJson,
        workflow.HostMetadata,
        workflow.ExecutionTimeoutSeconds,
        workflow.RetryPolicyJson,
        workflow.Mode,
        workflow.MaxConcurrentRuns,
        workflow.MaxQueuedRuns,
        workflow.OverflowBehavior)
    {
        CheckpointPolicyJson = workflow.CheckpointPolicyJson,
    };

    public static UpdateWorkflowRequest ToDto(WorkflowUpdate workflow) => new(
        workflow.Name,
        workflow.Description,
        workflow.DefinitionJson,
        workflow.InputParametersJson,
        workflow.OutputParametersJson,
        workflow.HostMetadata,
        workflow.ExecutionTimeoutSeconds,
        workflow.RetryPolicyJson,
        workflow.ChangeMessage,
        workflow.AutoPublish,
        workflow.Mode,
        workflow.MaxConcurrentRuns,
        workflow.MaxQueuedRuns,
        workflow.OverflowBehavior)
    {
        CheckpointPolicyJson = workflow.CheckpointPolicyJson,
        ExpectedRevision = workflow.ExpectedRevision,
    };

    public static WorkflowImportRequest ToDto(WorkflowImport import) => new(
        import.Definition,
        import.OverrideName,
        import.FolderId,
        import.DeviceIdMapping,
        import.RoomIdMapping);
}
