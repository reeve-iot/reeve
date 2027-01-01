using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.ContractsCodegen.Zod;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class AutomationsArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";
    private const string LeftOutWhenNull =
        "the backend leaves it out when it is null, and the schema reads it as null";

    private const string ExportMayLackIt = "an export file does not always carry it";

    public override string Name => "automations";

    public override void Define(AreaBuilder area)
    {
        area.Response<WorkflowSummaryResponse>()
            .Response<WorkflowResponse>()
            .Response<WorkflowEnabledResponse>()
            .Response<WorkflowEnabledStatesResponse>()
            .Response<WorkflowScriptHoldersResponse>()
            .Response<WorkflowBlockTypeResponse>()
            .Response<TriggerTypeResponse>()
            .Response<UpdateWorkflowResponse>()
            .Response<CreateWorkflowResponse>()
            .Response<DependentResponse>()
            .Response<WorkflowVersionSummaryResponse>()
            .Response<WorkflowVersionResponse>()
            .Response<WorkflowDiffResponse>()
            .Response<WorkflowScriptingMetadataResponse>()
            .Request<CreateWorkflowRequest>()
            .Request<UpdateWorkflowRequest>()
            .Request<ExecuteDebugSessionRequest>();
        area.Response<ReeveWorkflow.Editor.PortTypeVocabularyResponse>()
            .Response<ReeveWorkflow.Editor.DraftAnalysisResponse>()
            .Request<ReeveWorkflow.Editor.DraftAnalysisRequest>();
        area.Rename(typeof(PortAnalysisStates), "PortAnalysisState")
            .Member<PortAnalysis>(nameof(PortAnalysis.State)).Constants(typeof(PortAnalysisStates))
            .Member<PortAnalysis>(nameof(PortAnalysis.Expression)).Default(null, LeftOutWhenNull)
            .Member<PortAnalysis>(nameof(PortAnalysis.Projection)).Default(null, LeftOutWhenNull);
        area.Member<DependentResponse>(nameof(DependentResponse.BlocksDeletion)).Default(false, MayBeAbsent);
        area.Member<MissingReferenceResponse>(nameof(MissingReferenceResponse.CalledWorkflowId)).Default(null, MayBeAbsent)
            .Member<MissingReferenceResponse>(nameof(MissingReferenceResponse.CalledWorkflowName)).Default(null, MayBeAbsent);
        area.Member<WorkflowSummaryResponse>(nameof(WorkflowSummaryResponse.ImportWarningsJson)).Optional(MayBeAbsent)
            .Member<WorkflowSummaryResponse>(nameof(WorkflowSummaryResponse.HasUnpublishedChanges)).Default(false, MayBeAbsent)
            .Member<WorkflowSummaryResponse>(nameof(WorkflowSummaryResponse.CurrentVersionNumber)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.ExecutionTimeoutSeconds)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.RetryPolicyJson)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.CurrentVersionId)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.DraftVersionId)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.CurrentVersionNumber)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.DraftVersionNumber)).Optional(MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.Mode)).Default("Single", MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.MaxConcurrentRuns)).Default(1, MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.MaxQueuedRuns)).Default(10, MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.OverflowBehavior)).Default("Drop", MayBeAbsent)
            .Member<WorkflowResponse>(nameof(WorkflowResponse.DocumentsFrom)).Optional(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.ConfigurationSchema)).DefaultEmpty(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.SubCanvasNames)).DefaultEmpty(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.SubCanvasInputs)).DefaultEmpty(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.SubCanvasOutputs)).DefaultEmpty(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.HasDynamicPorts)).Default(false, MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.SupportsDeclaredOutputs)).Default(false, MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.RunsWorkflowFrom)).Optional(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.WaitBoundFrom)).Optional(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.TypeParameters)).Optional(MayBeAbsent)
            .Member<WorkflowBlockTypeResponse>(nameof(WorkflowBlockTypeResponse.DeclaredOutputsCollect)).Optional(MayBeAbsent)
            .Member<BlockPortResponse>(nameof(BlockPortResponse.AllowedValues)).Optional(MayBeAbsent)
            .Member<BlockPortResponse>(nameof(BlockPortResponse.ScopeVariables)).Optional(MayBeAbsent)
            .Member<BlockPortResponse>(nameof(BlockPortResponse.SecretValues)).Optional(MayBeAbsent)
            .Member<BlockConfigFieldResponse>(nameof(BlockConfigFieldResponse.AllowedValues)).Optional(MayBeAbsent);

        area.Response<WorkflowExecutionResponse>()
            .Response<PagedWorkflowExecutionsResponse>()
            .Response<WorkflowExecutionDetailResponse>()
            .Response<WorkflowExecutionSummaryResponse>()
            .Response<WorkflowExecutionStateDetailResponse>();
        area.Member<WorkflowExecutionDetailResponse>(nameof(WorkflowExecutionDetailResponse.Steps)).DefaultEmpty(MayBeAbsent)
            .Member<WorkflowExecutionDetailResponse>(nameof(WorkflowExecutionDetailResponse.OutputsJson)).Optional(MayBeAbsent);

        area.Response<AutomationHoldResponse>()
            .Response<AutomationSummaryResponse>()
            .Response<AutomationResponse>()
            .Response<AutomationFolderResponse>()
            .Request<CreateAutomationRequest>()
            .Request<UpdateAutomationRequest>()
            .Request<UpdateAutomationTriggerRequest>()
            .Request<CreateAutomationFolderRequest>()
            .Request<UpdateAutomationFolderRequest>()
            .Request<SetEnabledRequest>()
            .Request<SetDebugModeRequest>();
        area.Member<AutomationHoldResponse>(nameof(AutomationHoldResponse.Reason)).Constants(typeof(AutomationHoldReasons))
            .LooseEnum("a newer backend can hold an automation for a reason this build does not know");

        area.Member<AutomationTriggerResponse>(nameof(AutomationTriggerResponse.HasMissingDeviceReference)).Default(false, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.BrokenTriggerCount)).Default(0, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.TriggerMatchMode)).Default("Any", MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.ModelFindingCount)).Default(0, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.ModelDisabled)).Default(false, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.DisabledReason)).Default(null, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.ModelWarningCount)).Default(0, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.IsSwitchedOn)).Default(false, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.Holds)).DefaultEmpty(MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.MissingReferenceCount)).Default(0, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.MissingInputCount)).Default(0, MayBeAbsent)
            .Member<AutomationSummaryResponse>(nameof(AutomationSummaryResponse.MissingBlockCount)).Default(0, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.TriggerMatchMode)).Default("Any", MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.ModelFindingCount)).Default(0, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.ModelDisabled)).Default(false, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.DisabledReason)).Default(null, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.DisabledDetail)).Default(null, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.Repairable)).Default(false, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.ModelWarningCount)).Default(0, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.IsSwitchedOn)).Default(false, MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.Holds)).DefaultEmpty(MayBeAbsent)
            .Member<AutomationResponse>(nameof(AutomationResponse.MissingReferences)).DefaultEmpty(MayBeAbsent);

        area.Response<WorkflowExportDto>()
            .Response<Reeve.Contracts.WorkflowImportValidationResult>()
            .Response<BundleExportDto>()
            .Response<BundleImportValidationResult>()
            .Response<BundleBulkImportResult>()
            .Request<WorkflowImportRequest>()
            .Request<BundleImportFormRequest>();
        area.Member<WorkflowExportDto>(nameof(WorkflowExportDto.Description)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.InputParametersJson)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.OutputParametersJson)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.ExecutionTimeoutSeconds)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.RetryPolicyJson)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.Mode)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.MaxConcurrentRuns)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.MaxQueuedRuns)).Optional(ExportMayLackIt)
            .Member<WorkflowExportDto>(nameof(WorkflowExportDto.OverflowBehavior)).Optional(ExportMayLackIt)
            .Member<SceneExportDto>(nameof(SceneExportDto.Description)).Optional(ExportMayLackIt)
            .Member<SceneExportDto>(nameof(SceneExportDto.Icon)).Optional(ExportMayLackIt)
            .Member<SceneExportDto>(nameof(SceneExportDto.Color)).Optional(ExportMayLackIt)
            .Member<BundleManifest>(nameof(BundleManifest.Description)).Optional(ExportMayLackIt)
            .Member<BundleManifest>(nameof(BundleManifest.Author)).Optional(ExportMayLackIt)
            .Member<BundleManifest>(nameof(BundleManifest.License)).Optional(ExportMayLackIt)
            .Member<BundleManifestItem>(nameof(BundleManifestItem.Description)).Optional(ExportMayLackIt)
            .Member<BundleManifestItem>(nameof(BundleManifestItem.SourceId)).Optional(ExportMayLackIt);

        area.Response<WebhookResponse>()
            .Response<WebhookInvocationResponse>()
            .Request<ReplayWebhookRequest>();

        area.Response<AutomationNotificationEvent>()
            .Response<UserNotificationListResponse>();
        area.Member<AutomationNotificationEvent>(nameof(AutomationNotificationEvent.CameraMedia)).Optional(MayBeAbsent)
            .Member<AutomationNotificationEvent>(nameof(AutomationNotificationEvent.Id)).Optional(MayBeAbsent)
            .Member<UserNotificationResponse>(nameof(UserNotificationResponse.CameraMedia)).Optional(MayBeAbsent);

        area.Response<ExpressionContextSchemaResponse>()
            .Response<ExpressionPreviewResponse>()
            .Request<ExpressionPreviewRequest>();
        area.Member<ExpressionContextSchemaNode>(nameof(ExpressionContextSchemaNode.Children)).Optional(MayBeAbsent)
            .Member<ExpressionContextSchemaNode>(nameof(ExpressionContextSchemaNode.Description)).Optional(MayBeAbsent)
            .Member<ExpressionContextSchemaNode>(nameof(ExpressionContextSchemaNode.Label)).Optional(MayBeAbsent)
            .Member<ExpressionContextSchemaNode>(nameof(ExpressionContextSchemaNode.Reference)).Optional(MayBeAbsent)
            .Member<ExpressionPreviewResponse>(nameof(ExpressionPreviewResponse.Type)).Optional(MayBeAbsent)
            .Member<ExpressionPreviewResponse>(nameof(ExpressionPreviewResponse.Error)).Optional(MayBeAbsent)
            .Member<ExpressionPreviewResponse>(nameof(ExpressionPreviewResponse.ElapsedMicroseconds)).Optional(MayBeAbsent)
            .Member<ExpressionPreviewErrorDto>(nameof(ExpressionPreviewErrorDto.Suggestion)).Optional(MayBeAbsent)
            .Member<ExpressionPreviewErrorDto>(nameof(ExpressionPreviewErrorDto.RuleId)).Optional(MayBeAbsent);

        area.Response<HelperDto>()
            .Response<HelperValueChangedEvent>()
            .Response<HelperErrorResponse>()
            .Response<HelperTypeChangeRefusedResponse>()
            .Response<PreviewHelperExpressionResponse>()
            .Request<CreateHelperRequest>()
            .Request<UpdateHelperRequest>()
            .Request<SetHelperValueRequest>()
            .Request<IncrementHelperRequest>()
            .Request<PreviewHelperExpressionRequest>()
            .Rename(typeof(HelperTypes), "HelperType");
        area.Member<HelperDto>(nameof(HelperDto.ExpressionBody)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.EvaluationDebounceMs)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.Dependencies)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.LastEvaluationStatus)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.LastEvaluationDetail)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.LastEvaluationStatusChangedAtUtc)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.ResultType)).Optional(MayBeAbsent)
            .Member<HelperDto>(nameof(HelperDto.Version)).Optional(MayBeAbsent)
            .Member<PreviewHelperExpressionResponse>(nameof(PreviewHelperExpressionResponse.Type)).Optional(MayBeAbsent)
            .Member<PreviewHelperExpressionResponse>(nameof(PreviewHelperExpressionResponse.Error)).Optional(MayBeAbsent)
            .Member<PreviewHelperExpressionError>(nameof(PreviewHelperExpressionError.Position)).Optional(MayBeAbsent)
            .Member<PreviewHelperExpressionError>(nameof(PreviewHelperExpressionError.Suggestion)).Optional(MayBeAbsent);
        area.Member<HelperDto>(nameof(HelperDto.Type)).Constants(typeof(HelperTypes))
            .Member<CreateHelperRequest>(nameof(CreateHelperRequest.Type)).Constants(typeof(HelperTypes))
            .Member<UpdateHelperRequest>(nameof(UpdateHelperRequest.Type)).Constants(typeof(HelperTypes));

        area.Response<SceneSummaryResponse>()
            .Response<SceneResponse>()
            .Response<SceneActivationResult>()
            .Response<SceneDefinitionResponse>()
            .Request<CreateSceneRequest>()
            .Request<UpdateSceneRequest>()
            .Request<SetSceneEnabledRequest>()
            .Request<SceneDefinitionRequest>();
        area.Member<SceneDeviceActionResponse>(nameof(SceneDeviceActionResponse.DeviceMissing)).Default(false, MayBeAbsent)
            .Member<SceneSummaryResponse>(nameof(SceneSummaryResponse.ModelFindingCount)).Default(0, MayBeAbsent)
            .Member<SceneSummaryResponse>(nameof(SceneSummaryResponse.ModelWarningCount)).Default(0, MayBeAbsent)
            .Member<SceneSummaryResponse>(nameof(SceneSummaryResponse.MissingDeviceActionCount)).Default(0, MayBeAbsent)
            .Member<SceneSummaryResponse>(nameof(SceneSummaryResponse.DeviceIds)).DefaultEmpty(MayBeAbsent)
            .Member<SceneResponse>(nameof(SceneResponse.BypassExecutorPermissions)).Default(true, MayBeAbsent)
            .Member<SceneResponse>(nameof(SceneResponse.ModelFindingCount)).Default(0, MayBeAbsent)
            .Member<SceneResponse>(nameof(SceneResponse.ModelWarningCount)).Default(0, MayBeAbsent);
    }
}
