import { z } from 'zod'
import { storedSecretInventoryItemSchema, type StoredSecretLocation } from '../contracts/secretProviderContracts'
import {
  secretProvidersResponseSchema,
  secretProviderPolicySchema,
  secretProviderTestResponseSchema,
  storedSecretRevealResponseSchema,
  storedSecretBindResponseSchema,
  type SecretProviderTestRequest,
  type StoredSecretBindRequest,
  type StoredSecretRevealRequest,
  adminRoleSchema,
  adminSignInMethodsSchema,
  adminUserSchema,
  paginatedAuditEntriesSchema,
  auditFacetsSchema,
  permissionSchema,
  userDeviceAccessSchema,
  deviceAccessTimeWindowSchema,
  userSceneAccessSchema,
  sceneAccessTimeWindowSchema,
  type AuditLogFilter,
  type AuditFacetsFilter,
  type PaginationOptions,
  currentUserSchema,
  loginResponseSchema,
  loginOptionsSchema,
  oidcChallengeResponseSchema,
  oidcProviderSummaryResponseSchema,
  totpEnrollResponseSchema,
  totpStatusResponseSchema,
  webAuthnBeginAssertionResponseSchema,
  webAuthnBeginEnrollmentResponseSchema,
  webAuthnCredentialResponseSchema,
  webAuthnFinishEnrollmentResponseSchema,
  stepUpBeginResponseSchema,
  stepUpProviderBeginResponseSchema,
  stepUpVerifyResponseSchema,
  backupCodeRegenerateResponseSchema,
  adminClearWebAuthnResponseSchema,
  createPersonalAccessTokenResponseSchema,
  personalAccessTokenSchema,
  adminRevokeAllTokensResponseSchema,
  type CreatePersonalAccessTokenRequest,
  objectStorageBackendStateSchema,
  objectStorageProviderSchema,
  switchBackendResultSchema,
  purgeResultSchema,
  type SwitchBackendRequest,
} from '../contracts/generated/identity'
import { oidcCallbackResponseSchema } from '../contracts/authContracts'
import {
  deviceHistoryResponseSchema,
  rawPropertyWriteRequestSchema,
  canonicalCommandByValueRequestSchema,
  deviceCommandResponseSchema,
  deviceEventLogResponseSchema,
  cameraStreamInfoResponseSchema,
  type basicTilePreferencesSchema,
  logicalDeviceSchema,
  logicalDevicePagedResultSchema,
  mergeSuggestionSchema,
  detachedLogicalDeviceSchema,
  sourceRemovalNoticeSchema,
  type LogicalDeviceListFilter,
  type RenameLogicalDeviceRequest,
  type AssignRoomRequest,
  type SetFailoverPolicyRequest,
  type ReorderPrioritiesRequest,
  rediscoveryJobResponseSchema,
  type RediscoverRequest,
  removePhysicalDeviceResponseSchema,
  type RenamePhysicalDeviceRequest,
  type RenamePhysicalChannelsRequest,
} from '../contracts/generated/devices'
import {
  type AddPluginRepositoryRequest,
  autoUpdateSubscriptionSchema,
  type BlockedEgressFilter,
  type CreatePluginInstanceRequest,
  type CreateRepositoryCredentialRequest,
  discoveryCandidateResponseSchema,
  discoveryScanResponseSchema,
  type InstallPluginFromRepositoryRequest,
  installPluginFromRepositoryResponseSchema,
  integrationHealthResponseSchema,
  integrationResyncResponseSchema,
  integrationsResponseSchema,
  matterBridgeCommissioningStateResponseSchema,
  matterBridgeExposableSceneSchema,
  matterBridgeIdentityResponseSchema,
  matterBridgeScenesResponseSchema,
  matterBridgeStatusResponseSchema,
  mediaPlaneCamerasResponseSchema,
  mediaPlaneHardwareResponseSchema,
  mediaPlaneStatusResponseSchema,
  oidcSettingsResponseSchema,
  paginatedBlockedEgressResponseSchema,
  pluginDiagnosticsIframeAllowlistResponseSchema,
  pluginInstanceDeleteResponseSchema,
  pluginInstanceRemovalNoticeResponseSchema,
  pluginInstanceResponseSchema,
  pluginMarketplaceDetailSchema,
  pluginMarketplaceSearchResponseSchema,
  pluginNavEntryResponseSchema,
  pluginOperationSchema,
  pluginPermissionsResponseSchema,
  type PluginPoolDeployRequest,
  type PluginPoolUpdateRequest,
  pluginPoolDetailsResponseSchema,
  pluginPoolResponseSchema,
  pluginPoolSpreadResponseSchema,
  pluginPoolTypeResponseSchema,
  pluginReloadPreviewResponseSchema,
  pluginReloadResponseSchema,
  pluginRepositoryReleaseSchema,
  pluginRepositorySchema,
  pluginTypeResponseSchema,
  pluginUninstallResponseSchema,
  pluginViewResponseSchema,
  repositoryCredentialSchema,
  type ResolveParkedAutoUpdateRequest,
  type SetAutoUpdateModeRequest,
  type SetPluginInstanceEnabledRequest,
  type SetPluginRepositorySigningKeyRequest,
  type TestNotificationRequest,
  testNotificationResponseSchema,
  trustedSigningKeySchema,
  type TrustSigningKeyRequest,
  type UnblockEgressRequest,
  type UpdateEgressAllowlistEntryRequest,
  type UpdateMatterBridgeConfigRequest,
  type UpdateMatterBridgeDeviceExposureRequest,
  type UpdateMatterBridgeDeviceNameRequest,
  type UpdateMatterBridgeIdentityRequest,
  type UpdateMatterBridgeSceneExposureRequest,
  type UpdateMediaPlaneSwitchesRequest,
  type UpdateOidcSettingsRequest,
  type UpdatePluginInstanceRequest,
  type UpdatePluginPermissionsRequest,
} from '../contracts/generated/plugins'
import {
  matterBridgeDevicesResponseSchema,
  matterBridgeExposableDeviceSchema,
  type UpdateMatterBridgeDeviceOnOffKindRequest,
} from '../contracts/matterBridgeContracts'
import { mediaPlaneViewerStatsResponseSchema, type MediaPlaneViewerStatsWindow } from '../contracts/mediaPlaneContracts'
import { pluginDiagnosticsResponseSchema } from '../contracts/pluginContracts'
import type { PluginMarketplaceSearchParams } from '../contracts/pluginMarketplaceContracts'
import {
  type CreateEgressAllowlistRequest,
  egressAllowlistEntryListSchema,
  egressAllowlistEntryResponseSchema,
} from '../contracts/egress'
import { guidSchema } from '../contracts/primitives'
import {
  automationResponseSchema,
  automationSummaryResponseSchema,
  bundleBulkImportResultSchema,
  createWorkflowResponseSchema,
  dependentResponseSchema,
  pagedWorkflowExecutionsResponseSchema,
  updateWorkflowResponseSchema,
  workflowExecutionDetailResponseSchema,
  workflowExecutionStateDetailResponseSchema,
  type WorkflowExecutionStateStatus,
  workflowExecutionStateStatusSchema,
  workflowExecutionStepResponseSchema,
  workflowExecutionSummaryResponseSchema,
  type WorkflowExport,
  workflowExportSchema,
  workflowResponseSchema,
} from '../contracts/automationContracts'
import {
  blueprintDetailsSchema,
  blueprintInstallationSchema,
  blueprintRepositorySchema,
  blueprintRollbackResponseSchema,
  blueprintSummarySchema,
  installBlueprintResponseSchema,
  updateBlueprintResultSchema,
} from '../contracts/blueprintContracts'
import {
  automationFolderResponseSchema,
  automationTriggerResponseSchema,
  type BundleImportFormRequest,
  bundleImportValidationResultSchema,
  type CreateAutomationFolderRequest,
  type CreateAutomationRequest,
  type CreateAutomationTriggerRequest,
  type CreateSceneRequest,
  type CreateWorkflowRequest,
  type DraftAnalysisRequest,
  draftAnalysisResponseSchema,
  type ExecuteDebugSessionRequest,
  expressionContextSchemaResponseSchema,
  type ExpressionPreviewRequest,
  expressionPreviewResponseSchema,
  type IncrementHelperRequest,
  previewHelperExpressionResponseSchema,
  type SceneDefinitionRequest,
  sceneDefinitionResponseSchema,
  sceneResponseSchema,
  sceneSummaryResponseSchema,
  type SetDebugModeRequest,
  type SetEnabledRequest,
  type SetHelperValueRequest,
  triggerTypeResponseSchema,
  type UpdateAutomationFolderRequest,
  type UpdateAutomationRequest,
  type UpdateAutomationTriggerRequest,
  type UpdateSceneRequest,
  type UpdateWorkflowRequest,
  userNotificationListResponseSchema,
  webhookInvocationResponseSchema,
  webhookResponseSchema,
  workflowBlockTypeResponseSchema,
  workflowDiffResponseSchema,
  workflowEnabledResponseSchema,
  workflowEnabledStatesResponseSchema,
  type WorkflowImportRequest,
  workflowImportValidationResultSchema,
  workflowScriptHoldersResponseSchema,
  workflowScriptingMetadataResponseSchema,
  workflowSummaryResponseSchema as workflowSummaryResponseWireSchema,
  workflowVersionResponseSchema,
  workflowVersionSummaryResponseSchema,
} from '../contracts/generated/automations'
import {
  type AddBlueprintRepositoryRequest,
  bindingErrorSchema,
  blueprintMarketplaceDetailSchema,
  blueprintMarketplaceListSchema,
  type BlueprintRollbackRequest,
  blueprintUninstallResponseSchema,
  blueprintVersionSchema,
  type InstallBlueprintWithInputsRequest,
  installedBlueprintSchema,
  type RepairInstallationRequest,
  updateAvailableSchema,
  type UpdateBlueprintRepositoryRequest,
} from '../contracts/generated/blueprints'
import {
  type ConfigFlowStartRequest,
  configFlowStartResponseSchema,
  type ConfigFlowSubmitRequest,
  configFlowSubmitResponseSchema,
} from '../contracts/generated/configFlow'
import { type CreateHelperRequest, helperSchema, type UpdateHelperRequest } from '../contracts/helperContracts'
import { typedDeviceSummarySchema, typedDeviceDetailSchema } from '../contracts/typedDeviceContracts'
import {
  canonicalDeviceCommandRequestSchema,
  type CanonicalDeviceCommandRequest,
} from '../contracts/capabilityAvailability'
import {
  userDashboardResponseSchema,
  sharedDashboardResponseSchema,
  userTabEntryResponseSchema,
  historicalChartResponseSchema,
  statisticsResponseSchema,
  numericDevicePropertyResponseSchema,
  type CreateUserDashboardRequest,
  type UpdateUserDashboardRequest,
  type CreateSharedDashboardRequest,
  type UpdateSharedDashboardRequest,
  type UpdateTabConfigRequest,
  type PinSharedDashboardRequest,
  type HistoricalChartRequest,
  type StatisticsRequest,
  userPreferencesResponseSchema,
  updateUserPreferencesRequestSchema,
  type UpdateUserPreferencesRequest,
  type WidgetRepository,
  type AddWidgetRepositoryRequest,
  type UpdateWidgetRepositoryRequest,
  type WidgetSummary,
  type WidgetDetails,
  type WidgetInstallation,
  type WidgetUpdateAvailable,
  type WidgetPreviewSession,
  type WidgetGalleryPage,
  type WidgetGalleryDetail,
  type WidgetGalleryUpdateCheck,
  type WidgetGalleryInstalled,
  installedWidgetChoiceSchema,
  installedWidgetCompatibilitySchema,
  utilityMeterResponseSchema,
  mainMeterDevicesResponseSchema,
  homeUseResponseSchema,
  availableMeterPropertyResponseSchema,
  tariffPlanSummaryResponseSchema,
  tariffPlanResponseSchema,
  tariffVariableResponseSchema,
  tariffFormulaResponseSchema,
  tariffComponentResponseSchema,
  scheduledCoefficientRuleResponseSchema,
  validateFormulaResponseSchema,
  manualFormulaPreviewResponseSchema,
  historicalSensorPreviewResponseSchema,
  utilityAggregationResponseSchema,
  type CreateUtilityMeterRequest,
  type UpdateUtilityMeterRequest,
  type UpsertTariffFormulaRequest,
  type ValidateFormulaRequest,
  type UpsertScheduledCoefficientRuleRequest,
  type ManualFormulaPreviewRequest,
  type HistoricalSensorPreviewRequest,
  type UtilityAggregationRequest,
} from '../contracts/generated/dashboards'
import {
  alertDeliveryResponseSchema,
  alertListResponseSchema,
  alertSchema,
  deviceModelFindingSchema,
  type AlertDeliverySettings,
  type AlertListFilter,
  type AlertSnoozeDuration,
  type FindingObjectType,
} from '../contracts/alertContracts'
import {
  type CompleteOnboardingRequest,
  type RepairFlowSubmitRequest,
  type SystemReplicaRestartRequest,
  completeOnboardingResponseSchema,
  demoContentPreflightResponseSchema,
  demoContentSeedStatusResponseSchema,
  onboardingStatusResponseSchema,
  repairFlowStartResponseSchema,
  repairFlowSubmitResponseSchema,
  systemBackgroundWorkResponseSchema,
  systemReplicaLogsResponseSchema,
  systemReplicaRestartResponseSchema,
} from '../contracts/generated/ops'
import { systemStatusResponseSchema } from '../contracts/systemStatusContracts'
import { deviceModelEventListSchema } from '../contracts/deviceModelEventContracts'
import { physicalDeviceSummaryResponseSchema, physicalDeviceDetailResponseSchema } from '../contracts/physicalDevices'
import {
  babyMonitorCandidateSchema,
  babyMonitorLiveSessionSchema,
  babyMonitorProfileSchema,
  deviceAreaLabelsSchema,
  deviceAssignmentSchema,
  deviceMetadataSchema,
  geofenceResponseSchema,
  homeResponseSchema,
  roomSchema,
  userLocationResponseSchema,
  type CreateGeofenceRequest,
  type SetDeviceAreaLabelRequest,
  type UpdateGeofenceRequest,
  type UpdateHomeSettingsRequest,
  type UpdateUserLocationRequest,
} from '../contracts/generated/home'
import type { BabyMonitorProfileRequest } from '../contracts/babyMonitorContracts'
import { UNLABELLED_REPORTER } from '../contracts/locationContracts'
import type {
  CreateTariffPlanRequest,
  UpdateTariffPlanRequest,
  UpsertTariffComponentRequest,
  UpsertTariffVariableRequest,
} from '../contracts/utilityContracts'
import {
  objectStorageMigrationStateSchema,
  saveObjectStorageProviderRequestSchema,
  type SaveObjectStorageProviderRequest,
} from '../contracts/storageContracts'
import {
  workloadPreflightPreviewResponseSchema,
  workloadOrphanListSchema,
  workloadOrphanPurgeResultSchema,
  adoptionCandidateSchema,
  adoptionResultSchema,
  type WorkloadProviderEntry,
  workloadReferenceRolloutPendingResponseSchema,
} from '../contracts/workloadContracts'
import type { WorkloadProvider } from '../contracts/workloadProvider'
import {
  workloadConsentPreviewResponseSchema,
  workloadConsentRenewalResponseSchema,
  type WorkloadConsentRenewalRequest,
  retainedVolumeListResponseSchema,
  retainedVolumePurgeResponseSchema,
  workloadSettingsResponseSchema,
  workloadProviderProbeResultSchema,
  workloadNodeInventoryResponseSchema,
  workloadDeviceDiscoveryResponseSchema,
  workloadNetworkAttachmentListResponseSchema,
  workloadGatewayStatusResponseSchema,
  workloadInstanceListResponseSchema,
  workloadInstanceDetailResponseSchema,
  workloadLogsResponseSchema,
  workloadVolumeStatusResponseSchema,
  workloadVolumeResizeResponseSchema,
  workloadResourcesResponseSchema,
  workloadArtifactResponseSchema,
  workloadSessionDiagnosticsResponseSchema,
  workloadUpdateDiffResponseSchema,
  workloadUpdateStatusResponseSchema,
  workloadUpdateIntentDetailResponseSchema,
  workloadUpdateParkedResponseSchema,
  workloadUpdateAbandonResponseSchema,
  type SetWorkloadVolumeSizeRequest,
  type SetWorkloadResourcesRequest,
  workloadInstanceCommandResponseSchema,
  workloadForgetAvailabilityResponseSchema,
  workloadForgetResponseSchema,
  workloadTokenRotateResponseSchema,
  relocatePlanResponseSchema,
  relocateExecuteResponseSchema,
  type AdoptWorkloadRequest,
  type WorkloadOrchestratorConfig,
  type WorkloadParameterEditRequest,
  type RelocateRequest,
  type RelocateExecuteRequest,
} from '../contracts/generated/workloads'
import {
  applicationPreviewResponseSchema,
  applicationSchema,
  applicationTypeSchema,
  applicationUpdatePreviewResponseSchema,
  pluginPoolsUpdatePreviewResponseSchema,
  pluginPoolsUpdateStartedResponseSchema,
  type PluginPoolsUpdateRequest,
  type ApplicationDeployRequest,
  type ApplicationPreviewRequest,
  type ApplicationUpdatePreviewRequest,
  type ApplicationUpdateRequest,
} from '../contracts/generated/applications'
import { api as axiosInstance, apiRequest, apiRequestWithHeader } from './http'
import { submitWhilePluginLoads } from './flowSubmitRetry'
import type { RotationFilter } from '../features/devices/dial'

function withQuery(path: string, query: string | null | undefined): string {
  return query ? `${path}?${query}` : path
}

function withSegment(path: string, segment: string | null | undefined): string {
  return segment ? `${path}/${segment}` : path
}

const LOCATION_HISTORY_LIMIT = 500

export interface PresenceReporter {
  deviceKind?: string | null
  reporterLabel?: string | null
}

function reporterQuery(reporter: PresenceReporter | undefined, lead: '?' | '&'): string {
  if (!reporter) return ''
  const parts: string[] = []
  if (reporter.deviceKind) parts.push(`deviceKind=${encodeURIComponent(reporter.deviceKind)}`)
  parts.push(`reporterLabel=${encodeURIComponent(reporter.reporterLabel ?? UNLABELLED_REPORTER)}`)
  return `${lead}${parts.join('&')}`
}

function blueprintRerenderQuery(approveScripts?: boolean, discardDraft?: boolean): string {
  const parts: string[] = []
  if (approveScripts) parts.push('approveScripts=true')
  if (discardDraft) parts.push('discardDraft=true')
  return parts.length > 0 ? `?${parts.join('&')}` : ''
}

const sceneActivationResponseSchema = z.object({
  dispatchedActionCount: z.number(),
  skippedActions: z.array(
    z.object({
      deviceId: z.string(),
      capabilityKey: z.string(),
      reason: z.string(),
      detail: z.string().nullable(),
      code: z.string().nullable().optional(),
    }),
  ),
})

export type SceneActivationResponse = z.infer<typeof sceneActivationResponseSchema>

export type DeviceHistoryRange = {
  fromUtc?: string
  toUtc?: string
  limit?: number
}

export const apiClient = {
  alerts: {
    list: (filter: AlertListFilter = {}, signal?: AbortSignal) => {
      const params = new URLSearchParams()
      for (const [key, value] of Object.entries(filter)) {
        if (value !== undefined) params.set(key, String(value))
      }
      const qs = params.toString()
      return apiRequest({ method: 'GET', url: qs ? `/api/alerts?${qs}` : '/api/alerts' }, alertListResponseSchema, signal)
    },
    acknowledge: (id: string) => apiRequest({ method: 'POST', url: `/api/alerts/${id}/acknowledge` }, alertSchema.or(z.undefined())),
    snooze: (id: string, duration: AlertSnoozeDuration) => apiRequest({ method: 'POST', url: `/api/alerts/${id}/snooze`, data: { duration } }, alertSchema.or(z.undefined())),
    silence: (id: string) => apiRequest({ method: 'POST', url: `/api/alerts/${id}/silence`, data: {} }, alertSchema.or(z.undefined())),
    unsnooze: (id: string) => apiRequest({ method: 'DELETE', url: `/api/alerts/${id}/snooze` }, alertSchema.or(z.undefined())),
    unsilence: (id: string) => apiRequest({ method: 'DELETE', url: `/api/alerts/${id}/silence` }, alertSchema.or(z.undefined())),
    bubble: (signal?: AbortSignal) => apiRequest({ method: 'GET', url: '/api/alerts/bubble' }, alertListResponseSchema, signal),
    dismissFromBubble: (id: string) => apiRequest({ method: 'POST', url: `/api/alerts/${id}/bubble-dismiss` }, z.undefined()),
    getDelivery: (signal?: AbortSignal) => apiRequest({ method: 'GET', url: '/api/alerts/delivery' }, alertDeliveryResponseSchema, signal),
    putDelivery: (settings: AlertDeliverySettings) => apiRequest({ method: 'PUT', url: '/api/alerts/delivery', data: settings }, alertDeliveryResponseSchema),
  },
  system: {
    getStatus: (signal?: AbortSignal) => apiRequest({ method: 'GET', url: '/api/system/status' }, systemStatusResponseSchema, signal),
    getBackgroundWork: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/system/background-work' }, systemBackgroundWorkResponseSchema, signal),
    restartReplica: (replicaId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/system/replicas/${encodeURIComponent(replicaId)}/restart`,
          data: { confirm: true } satisfies SystemReplicaRestartRequest,
        },
        systemReplicaRestartResponseSchema,
      ),
    getReplicaLogs: (replicaId: string, count: number, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/system/replicas/${encodeURIComponent(replicaId)}/logs?count=${count}` },
        systemReplicaLogsResponseSchema,
        signal,
      ),
  },
  modelFindings: {
    forObject: (objectType: FindingObjectType, objectId: string, signal?: AbortSignal) => apiRequest(
      { method: 'GET', url: `/api/model-findings?objectType=${objectType}&objectId=${encodeURIComponent(objectId)}` },
      z.array(deviceModelFindingSchema), signal,
    ),
    forDevice: (deviceId: string, signal?: AbortSignal) => apiRequest(
      { method: 'GET', url: `/api/devices/${encodeURIComponent(deviceId)}/model-findings` },
      z.array(deviceModelFindingSchema), signal,
    ),
  },
  deviceModelEvents: {
    list: (deviceId: string, limit: number, signal?: AbortSignal) => apiRequest(
      { method: 'GET', url: `/api/devices/${encodeURIComponent(deviceId)}/model-events?limit=${limit}` },
      deviceModelEventListSchema, signal,
    ),
  },
  secrets: {
    policy: (signal?: AbortSignal) => apiRequest({ method: 'GET', url: '/api/secrets/policy' }, secretProviderPolicySchema, signal),
    providers: (signal?: AbortSignal) => apiRequest({ method: 'GET', url: '/api/secrets/providers' }, secretProvidersResponseSchema, signal),
    providerStatus: (signal?: AbortSignal) => apiRequest({ method: 'GET', url: '/api/secrets/providers/status' }, secretProvidersResponseSchema, signal),
    refreshReferences: (signal?: AbortSignal) => apiRequest({ method: 'POST', url: '/api/secrets/references/refresh', signal }, z.undefined()),
    browse: (id: string, path: string, signal?: AbortSignal) => apiRequest(
      { method: 'GET', url: `/api/secrets/providers/${encodeURIComponent(id)}/browse?path=${encodeURIComponent(path)}` }, z.array(z.string()), signal,
    ),
    versions: (id: string, path: string, signal?: AbortSignal) => apiRequest(
      { method: 'GET', url: `/api/secrets/providers/${encodeURIComponent(id)}/versions?path=${encodeURIComponent(path)}` }, z.array(z.string()), signal,
    ),
    test: (id: string, body: SecretProviderTestRequest) => apiRequest(
      { method: 'POST', url: `/api/secrets/providers/${encodeURIComponent(id)}/test`, data: body },
      secretProviderTestResponseSchema,
    ),
    storedValues: (signal?: AbortSignal) => apiRequest(
      { method: 'GET', url: '/api/secrets/stored-values' }, z.array(storedSecretInventoryItemSchema), signal,
    ),
    revealStoredValue: (location: StoredSecretLocation, stepUpToken: string) => apiRequest(
      { method: 'POST', url: '/api/secrets/stored-values/reveal', data: { location, stepUpToken } satisfies StoredSecretRevealRequest, credentialRecheck: true }, storedSecretRevealResponseSchema,
    ),
    bindStoredValue: (location: StoredSecretLocation, reference: string) => apiRequest(
      { method: 'POST', url: '/api/secrets/stored-values/bind', data: { location, reference } satisfies StoredSecretBindRequest }, storedSecretBindResponseSchema,
    ),
  },
  egress: {
    listAllowlist: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/admin/egress/allowlist' }, egressAllowlistEntryListSchema, signal),
    addAllowlist: (body: CreateEgressAllowlistRequest) =>
      apiRequest({ method: 'POST', url: '/api/admin/egress/allowlist', data: body }, egressAllowlistEntryListSchema),
    updateAllowlistEntry: (id: string, body: UpdateEgressAllowlistEntryRequest) =>
      apiRequest(
        { method: 'PATCH', url: `/api/admin/egress/allowlist/${id}`, data: body },
        egressAllowlistEntryResponseSchema,
      ),
    deleteAllowlistEntry: (id: string) =>
      apiRequest({ method: 'DELETE', url: `/api/admin/egress/allowlist/${id}` }, z.undefined()),
    unblock: (body: UnblockEgressRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/admin/egress/allowlist/unblock', data: body },
        egressAllowlistEntryResponseSchema,
      ),
    getBlocked: (filter: BlockedEgressFilter = {}, signal?: AbortSignal) => {
      const searchParams = new URLSearchParams()
      if (filter.host) searchParams.set('host', filter.host)
      if (filter.reason) searchParams.set('reason', filter.reason)
      if (filter.subsystem) searchParams.set('subsystem', filter.subsystem)
      if (filter.fromUtc) searchParams.set('fromUtc', filter.fromUtc)
      if (filter.toUtc) searchParams.set('toUtc', filter.toUtc)
      if (filter.page) searchParams.set('page', filter.page.toString())
      if (filter.pageSize) searchParams.set('pageSize', filter.pageSize.toString())
      const qs = searchParams.size > 0 ? `?${searchParams.toString()}` : ''
      return apiRequest(
        { method: 'GET', url: `/api/admin/egress/blocked${qs}` },
        paginatedBlockedEgressResponseSchema,
        signal,
      )
    },
    exportBlockedCsv: async (filter: BlockedEgressFilter = {}) => {
      const searchParams = new URLSearchParams()
      if (filter.host) searchParams.set('host', filter.host)
      if (filter.reason) searchParams.set('reason', filter.reason)
      if (filter.subsystem) searchParams.set('subsystem', filter.subsystem)
      if (filter.fromUtc) searchParams.set('fromUtc', filter.fromUtc)
      if (filter.toUtc) searchParams.set('toUtc', filter.toUtc)
      const qs = searchParams.size > 0 ? `?${searchParams.toString()}` : ''
      const url = `/api/admin/egress/blocked/export.csv${qs}`
      const response = await axiosInstance.get(url, { responseType: 'blob' })
      const blob = new Blob([response.data], { type: 'text/csv' })
      const objectUrl = URL.createObjectURL(blob)
      const a = document.createElement('a')
      a.href = objectUrl
      a.download = `blocked-egress_${new Date().toISOString().replace(/[:.]/g, '')}.csv`
      document.body.appendChild(a)
      a.click()
      a.remove()
      setTimeout(() => URL.revokeObjectURL(objectUrl), 100)
    },
  },
  auth: {
    login: (payload: { userName: string; password: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/login',
          data: payload,
        },
        loginResponseSchema,
      ),
    changeBootstrapPassword: (payload: {
      currentPassword: string
      newPassword: string
    }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/change-bootstrap-password',
          data: payload,
          credentialRecheck: true,
        },
        currentUserSchema,
      ),
    logout: () =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/logout',
        },
        z.undefined(),
      ),
    me: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/auth/me',
        },
        currentUserSchema,
        signal,
      ),
    getOidcProviders: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/auth/oidc/providers',
        },
        z.array(oidcProviderSummaryResponseSchema),
        signal,
      ),
    getLoginOptions: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/auth/login-options',
        },
        loginOptionsSchema,
        signal,
      ),
    createOidcChallenge: (payload: { providerId: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/oidc/challenge',
          data: payload,
        },
        oidcChallengeResponseSchema,
      ),
    handleOidcCallback: (searchParams: URLSearchParams) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/auth/oidc/callback?${searchParams.toString()}`,
        },
        oidcCallbackResponseSchema,
      ),
    verify2fa: (payload: { challengeToken: string; totp?: string; backupCode?: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/2fa/verify',
          data: payload,
        },
        loginResponseSchema,
      ),
    enroll2fa: (payload: { stepUpToken: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/2fa/enroll',
          data: payload,
        },
        totpEnrollResponseSchema,
      ),
    verifyEnrollment2fa: (payload: { totp: string; stepUpToken: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/2fa/verify-enrollment',
          data: payload,
        },
        z.undefined(),
      ),
    get2faStatus: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/users/me/2fa/status',
        },
        totpStatusResponseSchema,
        signal,
      ),
    disable2fa: (payload: { currentPassword: string; stepUpToken: string }) =>
      apiRequest(
        {
          method: 'DELETE',
          url: '/api/users/me/2fa',
          data: payload,
          credentialRecheck: true,
        },
        z.undefined(),
      ),
    beginWebAuthnEnrollment: (payload: { friendlyName: string; stepUpToken: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/2fa/webauthn/begin-enrollment',
          data: payload,
        },
        webAuthnBeginEnrollmentResponseSchema,
      ),
    finishWebAuthnEnrollment: (payload: {
      challengeToken: string
      attestationResponseJson: string
      stepUpToken: string
    }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/2fa/webauthn/finish-enrollment',
          data: payload,
        },
        webAuthnFinishEnrollmentResponseSchema,
      ),
    getWebAuthnCredentials: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/users/me/2fa/webauthn/credentials',
        },
        z.array(webAuthnCredentialResponseSchema),
        signal,
      ),
    renameWebAuthnCredential: (credentialId: string, payload: { friendlyName: string }) =>
      apiRequest(
        {
          method: 'PATCH',
          url: `/api/users/me/2fa/webauthn/credentials/${credentialId}`,
          data: payload,
        },
        webAuthnCredentialResponseSchema,
      ),
    revokeWebAuthnCredential: (credentialId: string, payload: { currentPassword: string; stepUpToken: string }) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/users/me/2fa/webauthn/credentials/${credentialId}`,
          data: payload,
          credentialRecheck: true,
        },
        z.undefined(),
      ),
    changePassword: (payload: {
      currentPassword: string
      newPassword: string
      confirmNewPassword: string
    }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/password',
          data: payload,
          credentialRecheck: true,
        },
        z.undefined(),
      ),
    createPassword: (payload: {
      newPassword: string
      confirmNewPassword: string
      stepUpToken: string
    }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/password/create',
          data: payload,
        },
        z.undefined(),
      ),
    beginWebAuthnAssertion: (payload: { challengeToken: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/2fa/webauthn/begin-assertion',
          data: payload,
        },
        webAuthnBeginAssertionResponseSchema,
      ),
    verifyWebAuthnAssertion: (payload: {
      challengeToken: string
      assertionResponseJson: string
      bindingVerifier?: string
    }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/auth/2fa/webauthn/verify-assertion',
          data: payload,
        },
        loginResponseSchema,
      ),
    beginStepUp: (payload: { purpose: string; bindingVerifier?: string }) =>
      apiRequest(
        { method: 'POST', url: '/api/users/me/step-up/begin', data: payload },
        stepUpBeginResponseSchema,
      ),
    verifyStepUp: (payload: { challengeToken: string; totp?: string; backupCode?: string; bindingVerifier?: string }) =>
      apiRequest(
        { method: 'POST', url: '/api/users/me/step-up/verify', data: payload, credentialRecheck: true },
        stepUpVerifyResponseSchema,
      ),
    verifyStepUpPassword: (payload: { challengeToken: string; password: string; bindingVerifier?: string }) =>
      apiRequest(
        { method: 'POST', url: '/api/users/me/step-up/verify-password', data: payload, credentialRecheck: true },
        stepUpVerifyResponseSchema,
      ),
    beginStepUpProvider: (payload: { challengeToken: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/step-up/provider/begin',
          data: payload,
          credentialRecheck: true,
        },
        stepUpProviderBeginResponseSchema,
      ),
    completeStepUpProvider: (payload: { state: string; code?: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/step-up/provider/callback',
          data: payload,
          credentialRecheck: true,
        },
        stepUpVerifyResponseSchema,
      ),
    beginStepUpAssertion: (payload: { challengeToken: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/step-up/webauthn/begin-assertion',
          data: payload,
          credentialRecheck: true,
        },
        webAuthnBeginAssertionResponseSchema,
      ),
    verifyStepUpAssertion: (payload: { challengeToken: string; assertionResponseJson: string; bindingVerifier?: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/step-up/webauthn/verify-assertion',
          data: payload,
          credentialRecheck: true,
        },
        stepUpVerifyResponseSchema,
      ),
    regenerateBackupCodes: (payload: { currentPassword: string; stepUpToken: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/2fa/backup-codes/regenerate',
          data: payload,
          credentialRecheck: true,
        },
        backupCodeRegenerateResponseSchema,
      ),
  },
  users: {
    getMyPreferences: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/users/me/preferences',
        },
        userPreferencesResponseSchema,
        signal,
      ),
    updateMyPreferences: (payload: UpdateUserPreferencesRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: '/api/users/me/preferences',
          data: updateUserPreferencesRequestSchema.parse(payload),
        },
        userPreferencesResponseSchema,
      ),
    addMyFavourite: (deviceId: string) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/users/me/preferences/favorites/${deviceId}`,
        },
        userPreferencesResponseSchema,
      ),
    removeMyFavourite: (deviceId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/users/me/preferences/favorites/${deviceId}`,
        },
        userPreferencesResponseSchema,
      ),
    getOnboardingStatus: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/users/me/onboarding',
        },
        onboardingStatusResponseSchema,
        signal,
      ),
    completeOnboarding: (payload: CompleteOnboardingRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/onboarding/complete',
          data: payload,
        },
        completeOnboardingResponseSchema,
      ),
    skipOnboarding: () =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/onboarding/skip',
        },
        z.unknown(),
      ),
    getDemoContentPreflight: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/users/me/onboarding/demo-preflight' },
        demoContentPreflightResponseSchema,
        signal,
      ),
  },
  personalAccessTokens: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/users/me/tokens',
        },
        z.array(personalAccessTokenSchema),
        signal,
      ),
    create: (payload: CreatePersonalAccessTokenRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/users/me/tokens',
          data: payload,
        },
        createPersonalAccessTokenResponseSchema,
      ),
    revoke: (tokenId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/users/me/tokens/${tokenId}`,
        },
        z.undefined(),
      ),
    assignablePermissions: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/users/me/tokens/permissions',
        },
        z.array(z.string()),
        signal,
      ),
  },
  rooms: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/rooms',
        },
        z.array(roomSchema),
        signal,
      ),
    create: (payload: { name: string; sortOrder: number; icon?: string | null }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/rooms',
          data: payload,
        },
        roomSchema,
      ),
    update: (roomId: string, payload: { name: string; sortOrder: number; icon?: string | null }) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/rooms/${roomId}`,
          data: payload,
        },
        roomSchema,
      ),
    delete: (roomId: string) => apiRequest({ method: 'DELETE', url: `/api/rooms/${roomId}` }, z.undefined()),
  },
  devices: {
    get: (deviceId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/devices/${encodeURIComponent(deviceId)}`,
        },
        typedDeviceDetailSchema,
      ),
    getTypedDevices: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/devices?view=lean',
        },
        z.array(typedDeviceSummarySchema),
        signal,
      ),
    getTypedDevice: (deviceId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/devices/${encodeURIComponent(deviceId)}`,
        },
        typedDeviceDetailSchema,
        signal,
      ),
    getCameraStreamInfo: (deviceId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/devices/${encodeURIComponent(deviceId)}/camera/stream-info`,
        },
        cameraStreamInfoResponseSchema,
        signal,
      ),
    getTypedDevicesBulk: (deviceIds: string[]) => {
      const searchParams = new URLSearchParams()
      for (const deviceId of deviceIds) {
        searchParams.append('ids', deviceId)
      }

      return apiRequest(
        {
          method: 'GET',
          url: `/api/devices/bulk?${searchParams.toString()}`,
        },
        z.array(typedDeviceDetailSchema),
      )
    },
    getHistory: (deviceId: string, metricName?: string, range?: DeviceHistoryRange, signal?: AbortSignal) => {
      const searchParams = new URLSearchParams()
      if (metricName) {
        searchParams.set('metricName', metricName)
      }
      if (range?.fromUtc) searchParams.set('fromUtc', range.fromUtc)
      if (range?.toUtc) searchParams.set('toUtc', range.toUtc)
      if (typeof range?.limit === 'number') searchParams.set('limit', String(range.limit))

      return apiRequest(
        {
          method: 'GET',
          url: withQuery(`/api/devices/${encodeURIComponent(deviceId)}/history`, searchParams.toString()),
        },
        deviceHistoryResponseSchema,
        signal,
      )
    },
    setRawProperties: (deviceId: string, payload: { properties: Record<string, unknown> }) => {
      const request = rawPropertyWriteRequestSchema.parse(payload)

      return apiRequest(
        {
          method: 'POST',
          url: `/api/devices/${encodeURIComponent(deviceId)}/raw-properties`,
          data: request,
        },
        deviceCommandResponseSchema,
      )
    },
    sendCanonicalCommandByValue: (deviceId: string, payload: { values: Record<string, unknown> }) => {
      const request = canonicalCommandByValueRequestSchema.parse(payload)

      return apiRequest(
        {
          method: 'POST',
          url: `/api/devices/${encodeURIComponent(deviceId)}/canonical-commands/by-value`,
          data: request,
        },
        deviceCommandResponseSchema,
      )
    },
    sendCanonicalCommand: (deviceId: string, payload: CanonicalDeviceCommandRequest) => {
      const request = canonicalDeviceCommandRequestSchema.parse(payload)

      return apiRequest(
        {
          method: 'POST',
          url: `/api/devices/${encodeURIComponent(deviceId)}/canonical-commands`,
          data: request,
        },
        deviceCommandResponseSchema,
      )
    },
    updateAssignment: (deviceId: string, payload: { roomId: string | null; categoryId: string | null }) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/devices/${encodeURIComponent(deviceId)}/assignment`,
          data: payload,
        },
        deviceAssignmentSchema,
      ),
    updateMetadata: (
      deviceId: string,
      payload: {
        friendlyName: string
        capabilityFriendlyNames?: Record<string, string | null>
        criticalCapabilities?: Record<string, boolean>
        freshnessTtlSecondsOverride?: number
      },
    ) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/devices/${encodeURIComponent(deviceId)}/metadata`,
          data: payload,
        },
        deviceMetadataSchema,
      ),
    getAreaLabels: (deviceId: string, signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: `/api/devices/${encodeURIComponent(deviceId)}/area-labels` }, deviceAreaLabelsSchema, signal),
    setAreaLabel: (deviceId: string, areaId: string, label: string | null) => {
      const request: SetDeviceAreaLabelRequest = { areaId, label }
      return apiRequest(
        { method: 'PUT', url: `/api/devices/${encodeURIComponent(deviceId)}/area-labels`, data: request },
        deviceAreaLabelsSchema,
      )
    },
  },
  physicalDevices: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/devices/sources' },
        z.array(physicalDeviceSummaryResponseSchema),
        signal,
      ),
    get: (deviceSourceId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/devices/sources/${deviceSourceId}` },
        physicalDeviceDetailResponseSchema,
        signal,
      ),
    rename: (deviceSourceId: string, friendlyName: string | null) => {
      const request: RenamePhysicalDeviceRequest = { friendlyName }

      return apiRequest(
        {
          method: 'PUT',
          url: `/api/devices/sources/${deviceSourceId}/name`,
          data: request,
        },
        physicalDeviceDetailResponseSchema,
      )
    },
    renameChannels: (deviceSourceId: string, channelFriendlyNames: Record<string, string | null>) => {
      const request: RenamePhysicalChannelsRequest = { channelFriendlyNames }

      return apiRequest(
        {
          method: 'PUT',
          url: `/api/devices/sources/${deviceSourceId}/channel-names`,
          data: request,
        },
        physicalDeviceDetailResponseSchema,
      )
    },
    rediscover: (deviceSourceId: string, request: RediscoverRequest = {}) =>
      apiRequest(
        { method: 'POST', url: `/api/devices/sources/${deviceSourceId}/rediscover`, data: request },
        rediscoveryJobResponseSchema,
      ),
    rediscoveryJob: (deviceSourceId: string, jobId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/devices/sources/${deviceSourceId}/rediscover/${jobId}` },
        rediscoveryJobResponseSchema,
        signal,
      ),
    removalNotices: (deviceSourceId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/devices/sources/${deviceSourceId}/removal-notices` },
        z.array(sourceRemovalNoticeSchema),
        signal,
      ),
    remove: (deviceSourceId: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/devices/sources/${deviceSourceId}` },
        removePhysicalDeviceResponseSchema,
      ),
    setRawProperties: (deviceSourceId: string, payload: { properties: Record<string, unknown> }) => {
      const request = rawPropertyWriteRequestSchema.parse(payload)

      return apiRequest(
        {
          method: 'POST',
          url: `/api/devices/sources/${deviceSourceId}/raw-properties`,
          data: request,
        },
        deviceCommandResponseSchema,
      )
    },
    sendCanonicalCommandByValue: (deviceSourceId: string, payload: { values: Record<string, unknown> }) => {
      const request = canonicalCommandByValueRequestSchema.parse(payload)

      return apiRequest(
        {
          method: 'POST',
          url: `/api/devices/sources/${deviceSourceId}/canonical-commands/by-value`,
          data: request,
        },
        deviceCommandResponseSchema,
      )
    },
    sendCanonicalCommand: (deviceSourceId: string, payload: CanonicalDeviceCommandRequest) => {
      const request = canonicalDeviceCommandRequestSchema.parse(payload)

      return apiRequest(
        {
          method: 'POST',
          url: `/api/devices/sources/${deviceSourceId}/canonical-commands`,
          data: request,
        },
        deviceCommandResponseSchema,
      )
    },
  },
  admin: {
    getUsers: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/admin/users',
        },
        z.array(adminUserSchema),
        signal,
      ),
    createUser: (payload: {
      userName: string
      displayName: string
      email?: string | null
      status: string
      password?: string | null
      roleIds?: string[]
    }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/admin/users',
          data: payload,
        },
        adminUserSchema,
      ),
    updateUser: (
      userId: string,
      payload: { displayName: string; email?: string | null; status: string; password?: string | null },
    ) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/users/${userId}`,
          data: payload,
        },
        adminUserSchema,
      ),
    getRoles: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/admin/roles',
        },
        z.array(adminRoleSchema),
        signal,
      ),
    createRole: (payload: { name: string; description: string; permissionCodes: string[] }) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/admin/roles',
          data: payload,
        },
        adminRoleSchema,
      ),
    updateRole: (roleId: string, payload: { name: string; description: string; permissionCodes: string[] }) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/roles/${roleId}`,
          data: payload,
        },
        adminRoleSchema,
      ),
    getPermissions: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/admin/permissions',
        },
        z.array(permissionSchema),
        signal,
      ),
    updateUserRoles: (userId: string, roleIds: string[]) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/users/${userId}/roles`,
          data: { roleIds },
        },
        adminUserSchema,
      ),
    getUserDeviceAccess: (userId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/admin/users/${userId}/device-access`,
        },
        z.array(userDeviceAccessSchema),
      ),
    updateUserDeviceAccess: (userId: string, deviceId: string, mode: string | null) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/users/${userId}/device-access/${deviceId}`,
          data: { mode },
        },
        userDeviceAccessSchema,
      ),
    getUserDeviceTimeWindows: (userId: string, deviceId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/admin/users/${userId}/device-access/${deviceId}/time-windows`,
        },
        z.array(deviceAccessTimeWindowSchema),
      ),
    setUserDeviceTimeWindows: (
      userId: string,
      deviceId: string,
      timeWindows: { dayOfWeek: string; startTime: string; endTime: string }[],
    ) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/users/${userId}/device-access/${deviceId}/time-windows`,
          data: { timeWindows },
        },
        z.array(deviceAccessTimeWindowSchema),
      ),
    getUserSceneAccess: (userId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/admin/users/${userId}/scene-access`,
        },
        z.array(userSceneAccessSchema),
      ),
    updateUserSceneAccess: (userId: string, sceneId: string, mode: string | null) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/users/${userId}/scene-access/${sceneId}`,
          data: { mode },
        },
        userSceneAccessSchema,
      ),
    getUserSceneTimeWindows: (userId: string, sceneId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/admin/users/${userId}/scene-access/${sceneId}/time-windows`,
        },
        z.array(sceneAccessTimeWindowSchema),
      ),
    setUserSceneTimeWindows: (
      userId: string,
      sceneId: string,
      timeWindows: { dayOfWeek: string; startTime: string; endTime: string }[],
    ) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/users/${userId}/scene-access/${sceneId}/time-windows`,
          data: { timeWindows },
        },
        z.array(sceneAccessTimeWindowSchema),
      ),
    getAudit: (filter: AuditLogFilter = {}, pagination: PaginationOptions = {}) => {
      const searchParams = new URLSearchParams()
      if (filter.fromUtc) searchParams.set('fromUtc', filter.fromUtc)
      if (filter.toUtc) searchParams.set('toUtc', filter.toUtc)
      if (filter.eventType) searchParams.set('eventType', filter.eventType)
      if (filter.scope) searchParams.set('scope', filter.scope)
      if (filter.actorUserId) searchParams.set('actorUserId', filter.actorUserId)
      if (filter.actionPrefix) searchParams.set('actionPrefix', filter.actionPrefix)
      if (pagination.page) searchParams.set('page', pagination.page.toString())
      if (pagination.pageSize) searchParams.set('pageSize', pagination.pageSize.toString())
      const qs = searchParams.size > 0 ? `?${searchParams.toString()}` : ''

      return apiRequest(
        {
          method: 'GET',
          url: `/api/admin/audit${qs}`,
        },
        paginatedAuditEntriesSchema,
      )
    },
    getAuditFacets: (filter: AuditFacetsFilter = {}) => {
      const searchParams = new URLSearchParams()
      if (filter.fromUtc) searchParams.set('fromUtc', filter.fromUtc)
      if (filter.toUtc) searchParams.set('toUtc', filter.toUtc)
      const qs = searchParams.size > 0 ? `?${searchParams.toString()}` : ''

      return apiRequest(
        {
          method: 'GET',
          url: `/api/admin/audit/facets${qs}`,
        },
        auditFacetsSchema,
      )
    },
    exportAuditCsv: async (filter: AuditLogFilter = {}) => {
      const searchParams = new URLSearchParams()
      if (filter.fromUtc) searchParams.set('fromUtc', filter.fromUtc)
      if (filter.toUtc) searchParams.set('toUtc', filter.toUtc)
      if (filter.eventType) searchParams.set('eventType', filter.eventType)
      if (filter.scope) searchParams.set('scope', filter.scope)
      if (filter.actorUserId) searchParams.set('actorUserId', filter.actorUserId)
      if (filter.actionPrefix) searchParams.set('actionPrefix', filter.actionPrefix)
      const qs = searchParams.size > 0 ? `?${searchParams.toString()}` : ''

      const url = `/api/admin/audit/export.csv${qs}`
      const response = await axiosInstance.get(url, { responseType: 'blob' })
      const blob = new Blob([response.data], { type: 'text/csv' })
      const objectUrl = URL.createObjectURL(blob)
      const a = document.createElement('a')
      a.href = objectUrl
      a.download = `audit-log_${new Date().toISOString().replace(/[:.]/g, '')}.csv`
      document.body.appendChild(a)
      a.click()
      a.remove()
      setTimeout(() => URL.revokeObjectURL(objectUrl), 100)
    },
    deleteUser: (userId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/admin/users/${userId}`,
        },
        z.undefined(),
      ),
    linkExternalIdentity: (userId: string, payload: { providerId: string; subject: string }) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/admin/users/${userId}/external-identities`,
          data: payload,
        },
        adminUserSchema,
      ),
    getSignInMethods: (userId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/admin/users/${userId}/sign-in-methods`,
        },
        adminSignInMethodsSchema,
        signal,
      ),
    unlinkExternalIdentity: (userId: string, linkId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/admin/users/${userId}/external-identities/${linkId}`,
        },
        adminUserSchema,
      ),
    deleteRole: (roleId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/admin/roles/${roleId}`,
        },
        z.undefined(),
      ),
    getUserTokens: (userId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/admin/users/${userId}/tokens`,
        },
        z.array(personalAccessTokenSchema),
        signal,
      ),
    revokeUserToken: (userId: string, tokenId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/admin/users/${userId}/tokens/${tokenId}`,
        },
        z.undefined(),
      ),
    revokeAllUserTokens: (userId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/admin/users/${userId}/tokens/revoke-all`,
        },
        adminRevokeAllTokensResponseSchema,
      ),
    clearUser2fa: (userId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/admin/users/${userId}/totp/clear`,
        },
        z.undefined(),
      ),
    clearUserWebAuthn: (userId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/admin/users/${userId}/webauthn/clear`,
        },
        adminClearWebAuthnResponseSchema,
      ),
  },
  integrations: {
    get: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/integrations',
        },
        integrationsResponseSchema,
        signal,
      ),
    updateOidc: (payload: UpdateOidcSettingsRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: '/api/integrations/oidc',
          data: payload,
        },
        oidcSettingsResponseSchema,
      ),
    getHealth: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/integrations/health',
        },
        integrationHealthResponseSchema,
      ),
    testNotification: (instanceId: string, payload: TestNotificationRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/integrations/${instanceId}/test-notification`,
          data: payload,
        },
        testNotificationResponseSchema,
      ),
  },
  applications: {
    types: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/applications/types' }, z.array(applicationTypeSchema), signal),
    list: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/applications' }, z.array(applicationSchema), signal),
    preview: (typeId: string, payload: ApplicationPreviewRequest) =>
      apiRequest(
        { method: 'POST', url: `/api/applications/types/${encodeURIComponent(typeId)}/preview`, data: payload },
        applicationPreviewResponseSchema,
      ),
    deploy: (typeId: string, payload: ApplicationDeployRequest) =>
      apiRequest(
        { method: 'POST', url: `/api/applications/types/${encodeURIComponent(typeId)}/deploy`, data: payload },
        applicationSchema,
      ),
    previewUpdate: (id: string, payload: ApplicationUpdatePreviewRequest) =>
      apiRequest(
        { method: 'POST', url: `/api/applications/${id}/update/preview`, data: payload },
        applicationUpdatePreviewResponseSchema,
      ),
    update: (id: string, payload: ApplicationUpdateRequest) =>
      apiRequest({ method: 'POST', url: `/api/applications/${id}/update`, data: payload }, applicationSchema),
    setEnabled: (id: string, enabled: boolean) =>
      apiRequest({ method: 'PUT', url: `/api/applications/${id}/enabled`, data: { enabled } }, applicationSchema),
    remove: (id: string, purgeData: boolean) =>
      apiRequest({ method: 'DELETE', url: `/api/applications/${id}?purgeData=${purgeData}` }, z.undefined()),
  },
  matterBridge: {
    getStatus: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/integrations/matter-bridge' },
        matterBridgeStatusResponseSchema,
        signal,
      ),
    updateConfig: (payload: UpdateMatterBridgeConfigRequest) =>
      apiRequest(
        { method: 'PUT', url: '/api/integrations/matter-bridge', data: payload },
        matterBridgeStatusResponseSchema,
      ),
    getIdentity: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/integrations/matter-bridge/identity' },
        matterBridgeIdentityResponseSchema,
        signal,
      ),
    updateIdentity: (payload: UpdateMatterBridgeIdentityRequest) =>
      apiRequest(
        { method: 'PUT', url: '/api/integrations/matter-bridge/identity', data: payload },
        matterBridgeIdentityResponseSchema,
      ),
    getDevices: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/integrations/matter-bridge/devices' },
        matterBridgeDevicesResponseSchema,
        signal,
      ),
    setDeviceExposure: (id: string, payload: UpdateMatterBridgeDeviceExposureRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/integrations/matter-bridge/devices/${id}`, data: payload },
        matterBridgeExposableDeviceSchema,
      ),
    setDeviceName: (id: string, payload: UpdateMatterBridgeDeviceNameRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/integrations/matter-bridge/devices/${id}/exported-name`, data: payload },
        matterBridgeExposableDeviceSchema,
      ),
    setDeviceOnOffKind: (id: string, payload: UpdateMatterBridgeDeviceOnOffKindRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/integrations/matter-bridge/devices/${id}/on-off-kind`, data: payload },
        matterBridgeExposableDeviceSchema,
      ),
    getScenes: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/integrations/matter-bridge/scenes' },
        matterBridgeScenesResponseSchema,
        signal,
      ),
    setSceneExposure: (id: string, payload: UpdateMatterBridgeSceneExposureRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/integrations/matter-bridge/scenes/${id}`, data: payload },
        matterBridgeExposableSceneSchema,
      ),
    resync: () =>
      apiRequest(
        { method: 'POST', url: '/api/integrations/matter-bridge/resync' },
        z.unknown(),
      ),
    openCommissioning: () =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/integrations/matter-bridge/commissioning/open',
          data: {},
        },
        matterBridgeCommissioningStateResponseSchema.nullable(),
      ),
    rotateCode: () =>
      apiRequest(
        { method: 'POST', url: '/api/integrations/matter-bridge/commissioning/rotate' },
        matterBridgeCommissioningStateResponseSchema.nullable(),
      ),
    removeFabric: (index: number) =>
      apiRequest(
        { method: 'POST', url: `/api/integrations/matter-bridge/fabrics/${index}/remove` },
        z.unknown(),
      ),
  },
  mediaPlane: {
    getStatus: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/admin/media-plane/status' },
        mediaPlaneStatusResponseSchema,
        signal,
      ),
    getViewerStats: (window: MediaPlaneViewerStatsWindow, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/admin/media-plane/viewer-stats?window=${window}` },
        mediaPlaneViewerStatsResponseSchema,
        signal,
      ),
    getCameras: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/admin/media-plane/cameras' },
        mediaPlaneCamerasResponseSchema,
        signal,
      ),
    getHardware: (refresh = false, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/admin/media-plane/hardware?refresh=${refresh}` },
        mediaPlaneHardwareResponseSchema,
        signal,
      ),
    updateSwitches: (payload: UpdateMediaPlaneSwitchesRequest) =>
      apiRequest(
        { method: 'PUT', url: '/api/admin/media-plane/switches', data: payload },
        mediaPlaneStatusResponseSchema,
      ),
  },
  dashboards: {
    getPersonal: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/dashboards/personal',
        },
        z.array(userDashboardResponseSchema),
      ),
    createPersonal: (payload: CreateUserDashboardRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/dashboards/personal',
          data: payload,
        },
        userDashboardResponseSchema,
      ),
    updatePersonal: (id: string, payload: UpdateUserDashboardRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/dashboards/personal/${id}`,
          data: payload,
        },
        userDashboardResponseSchema,
      ),
    deletePersonal: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/dashboards/personal/${id}`,
        },
        z.undefined(),
      ),
    publishPersonal: (id: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/dashboards/personal/${id}/publish`,
          data: {},
        },
        sharedDashboardResponseSchema,
      ),
    getShared: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/dashboards/shared',
        },
        z.array(sharedDashboardResponseSchema),
      ),
    createShared: (payload: CreateSharedDashboardRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/dashboards/shared',
          data: payload,
        },
        sharedDashboardResponseSchema,
      ),
    updateShared: (id: string, payload: UpdateSharedDashboardRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/dashboards/shared/${id}`,
          data: payload,
        },
        sharedDashboardResponseSchema,
      ),
    deleteShared: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/dashboards/shared/${id}`,
        },
        z.undefined(),
      ),
    setDefaultShared: (id: string) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/dashboards/shared/${id}/default`,
        },
        z.undefined(),
      ),
    getTabs: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/dashboards/tabs',
        },
        z.array(userTabEntryResponseSchema),
      ),
    updateTabs: (payload: UpdateTabConfigRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: '/api/dashboards/tabs',
          data: payload,
        },
        z.undefined(),
      ),
    pinShared: (payload: PinSharedDashboardRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/dashboards/tabs/pin',
          data: payload,
        },
        z.undefined(),
      ),
    unpinShared: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/dashboards/tabs/pin/${id}`,
        },
        z.undefined(),
      ),
  },
  plugins: {
    getTypes: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/plugins/types',
        },
        z.array(pluginTypeResponseSchema),
        signal,
      ),
    getNavigation: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/plugins/navigation',
        },
        z.array(pluginNavEntryResponseSchema),
        signal,
      ),
    getInstances: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/plugins/instances',
        },
        z.array(pluginInstanceResponseSchema),
        signal,
      ),
    getInstance: (instanceId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/plugins/instances/${instanceId}`,
        },
        pluginInstanceResponseSchema,
        signal,
      ),
    createInstance: (payload: CreatePluginInstanceRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/plugins/instances',
          data: payload,
        },
        pluginInstanceResponseSchema,
      ),
    updateInstance: (instanceId: string, payload: UpdatePluginInstanceRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/plugins/instances/${instanceId}`,
          data: payload,
        },
        pluginInstanceResponseSchema,
      ),
    removalNotice: (instanceId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/instances/${instanceId}/removal-notice` },
        pluginInstanceRemovalNoticeResponseSchema,
        signal,
      ),
    deleteInstance: (instanceId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/plugins/instances/${instanceId}`,
          headers: { Prefer: 'return=representation' },
        },
        pluginInstanceDeleteResponseSchema.or(z.undefined()),
      ),
    uninstallType: (pluginTypeId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}`,
          headers: { Prefer: 'return=representation' },
        },
        pluginUninstallResponseSchema.or(z.undefined()),
      ),
    getOperations: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/plugins/operations' }, z.array(pluginOperationSchema), signal),
    setEnabled: (instanceId: string, payload: SetPluginInstanceEnabledRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/plugins/instances/${instanceId}/enabled`,
          data: payload,
        },
        pluginInstanceResponseSchema,
      ),
    triggerResync: (instanceId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/plugins/instances/${instanceId}/resync`,
        },
        integrationResyncResponseSchema,
      ),
    reloadInstance: (instanceId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/plugins/instances/${instanceId}/reload`,
        },
        pluginReloadResponseSchema,
      ),
    getReloadPreview: (instanceId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/plugins/instances/${instanceId}/reload-preview`,
        },
        pluginReloadPreviewResponseSchema,
      ),
    diagnosticsUrl: (instanceId: string) => `/api/plugins/instances/${instanceId}/diagnostics`,
    downloadDiagnostics: async (instanceId: string): Promise<{ blob: Blob; filename: string }> => {
      const response = await axiosInstance.get(
        `/api/plugins/instances/${instanceId}/diagnostics`,
        { responseType: 'blob' },
      )
      const disposition: string = (response.headers['content-disposition'] as string | undefined) ?? ''
      const match = /filename="?([^";]+)"?/i.exec(disposition)
      const filename = match?.[1] ?? `diagnostics-${instanceId}.json`
      const blob = new Blob([response.data as BlobPart], { type: response.headers['content-type'] as string | undefined })
      return { blob, filename }
    },
    getView: (instanceId: string, viewId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/plugins/instances/${instanceId}/views/${viewId}`,
        },
        pluginViewResponseSchema,
        signal,
      ),
  },
  configFlow: {
    start: (payload: ConfigFlowStartRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/plugins/config-flow/start', data: payload },
        configFlowStartResponseSchema,
      ),
    submit: (flowId: string, payload: ConfigFlowSubmitRequest) =>
      submitWhilePluginLoads(() =>
        apiRequest(
          { method: 'POST', url: `/api/plugins/config-flow/${flowId}/submit`, data: payload },
          configFlowSubmitResponseSchema,
        ),
      ),
    abort: (flowId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/config-flow/${flowId}/abort` },
        z.undefined(),
      ),
  },
  optionsFlow: {
    start: (instanceId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/${instanceId}/options-flow/start` },
        configFlowStartResponseSchema,
      ),
  },
  actionFlow: {
    start: (instanceId: string, actionId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/${instanceId}/actions/${actionId}/start` },
        configFlowStartResponseSchema,
      ),
  },
  pluginDiagnostics: {
    getView: (instanceId: string) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/instances/${instanceId}/diagnostics-view` },
        pluginDiagnosticsResponseSchema,
      ),
    getIframeAllowlist: () =>
      apiRequest(
        { method: 'GET', url: '/api/plugins/diagnostics/iframe-allowlist' },
        pluginDiagnosticsIframeAllowlistResponseSchema,
      ),
  },
  automations: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/automations',
        },
        z.array(automationSummaryResponseSchema),
        signal,
      ),
    get: (id: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/automations/${id}`,
        },
        automationResponseSchema,
      ),
    create: (payload: CreateAutomationRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/automations',
          data: payload,
        },
        automationResponseSchema,
      ),
    update: (id: string, payload: UpdateAutomationRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/automations/${id}`,
          data: payload,
        },
        automationResponseSchema,
      ),
    delete: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/automations/${id}`,
        },
        z.undefined(),
      ),
    setEnabled: (id: string, payload: SetEnabledRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/automations/${id}/enabled`,
          data: payload,
        },
        automationResponseSchema,
      ),
    setDebugMode: (id: string, payload: SetDebugModeRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/automations/${id}/debug`,
          data: payload,
        },
        automationResponseSchema,
      ),
    addTrigger: (id: string, payload: CreateAutomationTriggerRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/automations/${id}/triggers`,
          data: payload,
        },
        automationTriggerResponseSchema,
      ),
    updateTrigger: (id: string, triggerId: string, payload: UpdateAutomationTriggerRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/automations/${id}/triggers/${triggerId}`,
          data: payload,
        },
        automationTriggerResponseSchema,
      ),
    deleteTrigger: (id: string, triggerId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/automations/${id}/triggers/${triggerId}`,
        },
        z.undefined(),
      ),
    getExecutions: (id: string, hasErrors?: boolean, status?: string, skip?: number, take?: number) => {
      const params = new URLSearchParams()
      if (hasErrors !== undefined) params.set('hasErrors', String(hasErrors))
      if (status) params.set('status', status)
      if (skip !== undefined && skip > 0) params.set('skip', String(skip))
      if (take !== undefined) params.set('take', String(take))
      const qs = params.toString()
      const url = qs ? `/api/automations/${id}/executions?${qs}` : `/api/automations/${id}/executions`
      return apiRequest(
        {
          method: 'GET',
          url,
        },
        pagedWorkflowExecutionsResponseSchema,
      )
    },
    getExecution: (id: string, executionId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/automations/${id}/executions/${executionId}`,
        },
        workflowExecutionDetailResponseSchema,
      ),
    webhooks: {
      list: (signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: '/api/automations/webhooks',
          },
          z.array(webhookResponseSchema),
          signal,
        ),
      getInvocations: (webhookId: string, limit?: number, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: withQuery(`/api/automations/webhooks/${webhookId}/invocations`, limit ? `limit=${limit}` : ''),
          },
          z.array(webhookInvocationResponseSchema),
          signal,
        ),
      replay: (webhookId: string, invocationId: string) =>
        apiRequest(
          {
            method: 'POST',
            url: `/api/automations/webhooks/${webhookId}/replay/${invocationId}`,
          },
          z.unknown(),
        ),
    },
  },
  automationFolders: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/automation-folders',
        },
        z.array(automationFolderResponseSchema),
        signal,
      ),
    get: (id: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/automation-folders/${id}`,
        },
        automationFolderResponseSchema,
      ),
    create: (payload: CreateAutomationFolderRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/automation-folders',
          data: payload,
        },
        automationFolderResponseSchema,
      ),
    update: (id: string, payload: UpdateAutomationFolderRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/automation-folders/${id}`,
          data: payload,
        },
        automationFolderResponseSchema,
      ),
    delete: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/automation-folders/${id}`,
        },
        z.undefined(),
      ),
  },
  workflows: {
    list: async (signal?: AbortSignal) => {
      const [summaries, enabledStates] = await Promise.all([
        apiRequest({ method: 'GET', url: '/api/workflows' }, z.array(workflowSummaryResponseWireSchema), signal),
        apiRequest({ method: 'GET', url: '/api/workflows/enabled' }, workflowEnabledStatesResponseSchema, signal),
      ])
      const disabled = new Set(enabledStates.disabledWorkflowIds)
      return summaries.map((summary) => ({ ...summary, isEnabled: !disabled.has(summary.id) }))
    },
    scriptHolders: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/workflows/script-holders' }, workflowScriptHoldersResponseSchema, signal),
    portTypes: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/workflows/port-types' }, z.unknown(), signal),
    analyzeDraft: (payload: DraftAnalysisRequest, signal?: AbortSignal) =>
      apiRequest({ method: 'POST', url: '/api/workflows/analysis', data: payload }, draftAnalysisResponseSchema, signal),
    get: (id: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}`,
        },
        workflowResponseSchema,
      ),
    create: (payload: CreateWorkflowRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/workflows',
          data: payload,
        },
        createWorkflowResponseSchema,
      ),
    update: (id: string, payload: UpdateWorkflowRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/workflows/${id}`,
          data: payload,
        },
        updateWorkflowResponseSchema,
      ),
    setEnabled: (id: string, payload: SetEnabledRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/workflows/${id}/enabled`, data: payload },
        workflowEnabledResponseSchema,
      ),
    dependents: (id: string, signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: `/api/workflows/${id}/dependents` }, z.array(dependentResponseSchema), signal),
    delete: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/workflows/${id}`,
        },
        z.undefined(),
      ),
    activeRuns: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workflows/${id}/active-runs` },
        z.object({ runs: z.array(workflowExecutionSummaryResponseSchema), moreRunning: z.boolean() }),
        signal,
      ),
    cancelRun: (id: string, executionId: string) =>
      apiRequest({ method: 'POST', url: `/api/workflows/${id}/active-runs/${executionId}/cancel` }, z.undefined()),
    getExecutions: (id: string, hasErrors?: boolean, status?: string, skip?: number, take?: number) => {
      const params = new URLSearchParams()
      if (hasErrors !== undefined) params.set('hasErrors', String(hasErrors))
      if (status) params.set('status', status)
      if (skip !== undefined && skip > 0) params.set('skip', String(skip))
      if (take !== undefined) params.set('take', String(take))
      const qs = params.toString()
      const url = qs ? `/api/workflows/${id}/executions?${qs}` : `/api/workflows/${id}/executions`
      return apiRequest(
        {
          method: 'GET',
          url,
        },
        pagedWorkflowExecutionsResponseSchema,
      )
    },
    getExecution: (id: string, executionId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}/executions/${executionId}`,
        },
        workflowExecutionDetailResponseSchema,
      ),
    getExecutionReplay: (id: string, executionId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}/executions/${executionId}/replay`,
        },
        z.array(workflowExecutionStepResponseSchema),
      ),
    export: (id: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}/export`,
        },
        workflowExportSchema,
      ),
    validateImport: (payload: WorkflowExport) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/workflows/import/validate',
          data: payload,
        },
        workflowImportValidationResultSchema,
      ),
    import: (payload: WorkflowImportRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/workflows/import',
          data: payload,
        },
        createWorkflowResponseSchema,
      ),
    getVersions: (id: string, page: number = 1, pageSize: number = 20, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}/versions?page=${page}&pageSize=${pageSize}`,
        },
        z.array(workflowVersionSummaryResponseSchema),
        signal,
      ),
    getVersion: (id: string, versionNumber: number, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}/versions/${versionNumber}`,
        },
        workflowVersionResponseSchema,
        signal,
      ),
    diffVersions: (id: string, versionA: number, versionB: number, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/${id}/versions/${versionA}/diff/${versionB}`,
        },
        workflowDiffResponseSchema,
        signal,
      ),
    rollback: (id: string, versionNumber: number) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/workflows/${id}/versions/${versionNumber}/rollback`,
        },
        workflowResponseSchema,
      ),
    publish: (id: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/workflows/${id}/publish`,
        },
        workflowResponseSchema,
      ),
    exportBundle: async (workflowIds: string[], sceneIds: string[] = []) => {
      const ids = workflowIds.join(',')
      const sceneIdParams = sceneIds.length > 0 ? `&sceneIds=${sceneIds.join(',')}` : ''
      const response = await axiosInstance.get(
        `/api/workflows/bundle/export?ids=${ids}${sceneIdParams}`,
        { responseType: 'blob' },
      )
      return new Blob([response.data as BlobPart], { type: response.headers['content-type'] as string | undefined })
    },
    validateBundle: (file: File) => {
      const formData = new FormData()
      formData.append('file', file)
      return apiRequest(
        {
          method: 'POST',
          url: '/api/workflows/bundle/validate',
          data: formData,
          headers: {
            'Content-Type': 'multipart/form-data',
          },
        },
        bundleImportValidationResultSchema,
      )
    },
    importBundle: (file: File, request: BundleImportFormRequest) => {
      const formData = new FormData()
      formData.append('file', file)
      formData.append('deviceIdMapping', JSON.stringify(request.deviceIdMapping || {}))
      formData.append('roomIdMapping', JSON.stringify(request.roomIdMapping || {}))
      formData.append('workflowNameOverrides', JSON.stringify(request.workflowNameOverrides || {}))
      formData.append('sceneNameOverrides', JSON.stringify(request.sceneNameOverrides || {}))
      if (request.folderId) {
        formData.append('folderId', request.folderId)
      }
      return apiRequest(
        {
          method: 'POST',
          url: '/api/workflows/bundle/import',
          data: formData,
          headers: {
            'Content-Type': 'multipart/form-data',
          },
        },
        bundleBulkImportResultSchema,
      )
    },
  },
  workflowExecutions: {
    list: async (params?: {
      workflowId?: string
      statuses?: readonly WorkflowExecutionStateStatus[]
      pluginTypeId?: string
      fromUtc?: string
      toUtc?: string
      page?: number
      pageSize?: number
    }, signal?: AbortSignal) => {
      const qs = new URLSearchParams()
      if (params?.workflowId) qs.set('workflowId', params.workflowId)
      for (const status of params?.statuses ?? []) qs.append('status', workflowExecutionStateStatusSchema.parse(status))
      if (params?.pluginTypeId) qs.set('pluginTypeId', params.pluginTypeId)
      if (params?.fromUtc) qs.set('fromUtc', params.fromUtc)
      if (params?.toUtc) qs.set('toUtc', params.toUtc)
      if (params?.page) qs.set('page', String(params.page))
      if (params?.pageSize) qs.set('pageSize', String(params.pageSize))
      const url = qs.toString() ? `/api/workflows/executions?${qs}` : '/api/workflows/executions'
      const answer = await apiRequestWithHeader(
        { method: 'GET', url }, z.array(workflowExecutionSummaryResponseSchema), 'reeve-applied-filters', signal,
      )
      return {
        executions: answer.data,
        appliedFilters: answer.header?.split(',').map((name) => name.trim()).filter((name) => name.length > 0) ?? null,
      }
    },
    get: (executionId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workflows/executions/${executionId}` },
        workflowExecutionStateDetailResponseSchema,
        signal,
      ),
    cancel: (executionId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workflows/executions/${executionId}/cancel` },
        z.undefined(),
      ),
  },
  workflowBlocks: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/workflow-blocks',
        },
        z.array(workflowBlockTypeResponseSchema),
        signal,
      ),
    scriptingMetadata: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/workflow-scripting-metadata',
        },
        workflowScriptingMetadataResponseSchema,
        signal,
      ),
  },

  workflowDebug: {
    createSession: (workflowId: string, breakpointNodeIds?: string[]) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/workflows/${workflowId}/debug-sessions`,
          data: breakpointNodeIds ? { breakpointNodeIds } : {},
        },
        z.object({
          id: z.string(),
          workflowId: z.string(),
          workflowExecutionLogId: z.string().nullable(),
          ownerUserId: z.string(),
          breakpointsJson: z.string(),
          currentPauseNodeId: z.string().nullable(),
          status: z.string(),
          createdAtUtc: z.string(),
          lastActivityUtc: z.string(),
        }),
      ),

    executeSession: (sessionId: string, inputParametersJson?: string | null) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/workflows/debug-sessions/${sessionId}/execute`,
          data: { inputParametersJson: inputParametersJson ?? null } satisfies ExecuteDebugSessionRequest,
        },
        z.object({
          id: z.string(),
          workflowId: z.string(),
          workflowExecutionLogId: z.string().nullable(),
          ownerUserId: z.string(),
          breakpointsJson: z.string(),
          currentPauseNodeId: z.string().nullable(),
          status: z.string(),
          createdAtUtc: z.string(),
          lastActivityUtc: z.string(),
        }),
      ),

    getSession: (sessionId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/debug-sessions/${sessionId}`,
        },
        z.object({
          id: z.string(),
          workflowId: z.string(),
          workflowExecutionLogId: z.string().nullable(),
          ownerUserId: z.string(),
          breakpointsJson: z.string(),
          currentPauseNodeId: z.string().nullable(),
          status: z.string(),
          createdAtUtc: z.string(),
          lastActivityUtc: z.string(),
        }),
        signal,
      ),

    getSnapshots: (sessionId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/workflows/debug-sessions/${sessionId}/snapshots`,
        },
        z.array(
          z.object({
            id: z.string(),
            debugSessionId: z.string(),
            nodeId: z.string(),
            capturedAtUtc: z.string(),
            inputsJson: z.string(),
            outputsJson: z.string().nullable(),
            variablesJson: z.string(),
            expressionEvalsJson: z.string(),
          }),
        ),
        signal,
      ),

    deleteSession: (sessionId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/workflows/debug-sessions/${sessionId}`,
        },
        z.undefined(),
      ),
  },
  triggerTypes: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/trigger-types',
        },
        z.array(triggerTypeResponseSchema),
        signal,
      ),
  },
  events: {
    list: (params?: { deviceId?: string | null; limit?: number; rotations?: RotationFilter }, signal?: AbortSignal) => {
      const searchParams = new URLSearchParams()
      if (params?.deviceId) {
        searchParams.set('deviceId', params.deviceId)
      }
      if (params?.limit != null) {
        searchParams.set('limit', String(params.limit))
      }
      if (params?.rotations) {
        searchParams.set('rotations', params.rotations)
      }
      const queryString = searchParams.toString()
      return apiRequest(
        {
          method: 'GET',
          url: queryString ? `/api/events?${queryString}` : '/api/events',
        },
        z.array(deviceEventLogResponseSchema),
        signal,
      )
    },
  },
  geofences: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/geofences',
        },
        z.array(geofenceResponseSchema),
        signal,
      ),
    get: (id: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/geofences/${id}`,
        },
        geofenceResponseSchema,
      ),
    create: (payload: CreateGeofenceRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/geofences',
          data: payload,
        },
        geofenceResponseSchema,
      ),
    update: (id: string, payload: UpdateGeofenceRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/geofences/${id}`,
          data: payload,
        },
        z.undefined(),
      ),
    dependents: (id: string, signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: `/api/geofences/${id}/dependents` }, z.array(dependentResponseSchema), signal),
    delete: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/geofences/${id}`,
        },
        z.undefined(),
      ),
  },
  notifications: {
    list: (after: number | undefined, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/notifications', params: { after, limit: 50 } },
        userNotificationListResponseSchema,
        signal,
      ),
  },
  babyMonitor: {
    list: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/baby-monitor/profiles' }, z.array(babyMonitorProfileSchema), signal),
    create: (payload: BabyMonitorProfileRequest) =>
      apiRequest({ method: 'POST', url: '/api/baby-monitor/profiles', data: payload }, babyMonitorProfileSchema),
    update: (id: string, payload: BabyMonitorProfileRequest) =>
      apiRequest({ method: 'PUT', url: `/api/baby-monitor/profiles/${id}`, data: payload }, babyMonitorProfileSchema),
    delete: (id: string) =>
      apiRequest({ method: 'DELETE', url: `/api/baby-monitor/profiles/${id}` }, z.undefined()),
    liveSessions: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/baby-monitor/profiles/${id}/live-sessions` },
        z.array(babyMonitorLiveSessionSchema),
        signal,
      ),
    candidates: (cameraDeviceId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/baby-monitor/candidates', params: { cameraDeviceId } },
        z.array(babyMonitorCandidateSchema),
        signal,
      ),
    soundClasses: (cameraDeviceId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/baby-monitor/sound-classes', params: { cameraDeviceId } },
        z.array(z.string()),
        signal,
      ),
  },
  helpers: {
    previewExpression: (expressionBody: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/helpers/preview-expression',
          data: { expressionBody },
        },
        previewHelperExpressionResponseSchema,
        signal,
      ),
    list: (deviceId?: string | null, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: deviceId ? `/api/helpers?deviceId=${encodeURIComponent(deviceId)}` : '/api/helpers',
        },
        z.array(helperSchema),
        signal,
      ),
    listReadingDevice: (deviceId: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/helpers/reading-device/${encodeURIComponent(deviceId)}`,
        },
        z.array(helperSchema),
        signal,
      ),
    get: (id: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/helpers/${id}`,
        },
        helperSchema,
      ),
    create: (payload: CreateHelperRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/helpers',
          data: payload,
        },
        helperSchema,
      ),
    update: (id: string, payload: UpdateHelperRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/helpers/${id}`,
          data: payload,
        },
        helperSchema,
      ),
    delete: (id: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/helpers/${id}`,
        },
        z.undefined(),
      ),
    setValue: (id: string, payload: SetHelperValueRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/helpers/${id}/value`,
          data: payload,
        },
        helperSchema,
      ),
    increment: (id: string, payload: IncrementHelperRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/helpers/${id}/increment`,
          data: payload,
        },
        helperSchema,
      ),
  },
  scenes: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/scenes',
        },
        z.array(sceneSummaryResponseSchema),
        signal,
      ),
    get: (sceneId: string) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/scenes/${sceneId}`,
        },
        sceneResponseSchema,
      ),
    create: (payload: CreateSceneRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/scenes',
          data: payload,
        },
        sceneResponseSchema,
      ),
    update: (sceneId: string, payload: UpdateSceneRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/scenes/${sceneId}`,
          data: payload,
        },
        sceneResponseSchema,
      ),
    dependents: (sceneId: string, signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: `/api/scenes/${sceneId}/dependents` }, z.array(dependentResponseSchema), signal),
    delete: (sceneId: string) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/scenes/${sceneId}`,
        },
        z.undefined(),
      ),
    activate: (sceneId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/scenes/${sceneId}/activate`,
        },
        sceneActivationResponseSchema,
      ),
    setEnabled: (sceneId: string, enabled: boolean) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/scenes/${sceneId}/enabled`,
          data: { isEnabled: enabled },
        },
        z.undefined(),
      ),
    generateFromCurrentState: (payload: SceneDefinitionRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/scenes/from-current-state',
          data: payload,
        },
        sceneDefinitionResponseSchema,
      ),
  },
  analytics: {
    getNumericProperties: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/analytics/properties' },
        z.array(numericDevicePropertyResponseSchema),
        signal,
      ),
    getChartData: (request: HistoricalChartRequest, signal?: AbortSignal) =>
      apiRequest(
        { method: 'POST', url: '/api/analytics/chart', data: request },
        historicalChartResponseSchema,
        signal,
      ),
    getStatistics: (request: StatisticsRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/analytics/statistics', data: request },
        statisticsResponseSchema,
      ),
  },
  logicalDevices: {
    list: (filter: LogicalDeviceListFilter = {}) => {
      const searchParams = new URLSearchParams()
      if (filter.roomId) searchParams.set('roomId', filter.roomId)
      if (filter.deviceType) searchParams.set('deviceType', filter.deviceType)
      if (filter.searchTerm) searchParams.set('searchTerm', filter.searchTerm)
      if (filter.pageIndex !== undefined) searchParams.set('pageIndex', String(filter.pageIndex))
      if (filter.pageSize !== undefined) searchParams.set('pageSize', String(filter.pageSize))
      const qs = searchParams.size > 0 ? `?${searchParams.toString()}` : ''
      return apiRequest(
        { method: 'GET', url: `/api/logical-devices${qs}` },
        logicalDevicePagedResultSchema,
      )
    },
    get: (id: string) =>
      apiRequest(
        { method: 'GET', url: `/api/logical-devices/${id}` },
        logicalDeviceSchema,
      ),
    removalNotices: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/logical-devices/${id}/removal-notices` },
        z.array(sourceRemovalNoticeSchema),
        signal,
      ),
    merge: (targetId: string, sourceLogicalDeviceId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/logical-devices/${targetId}/merge/${sourceLogicalDeviceId}` },
        guidSchema,
      ),
    detachSource: (id: string, sourceId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/logical-devices/${id}/sources/${sourceId}/detach` },
        detachedLogicalDeviceSchema,
      ),
    promotePrimary: (id: string, sourceId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/logical-devices/${id}/sources/${sourceId}/promote` },
        z.undefined(),
      ),
    setFailoverPolicy: (id: string, request: SetFailoverPolicyRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/logical-devices/${id}/failover-policy`, data: request },
        z.undefined(),
      ),
    setBasicTile: (id: string, request: z.infer<typeof basicTilePreferencesSchema>) =>
      apiRequest(
        { method: 'PUT', url: `/api/logical-devices/${id}/basic-tile`, data: request },
        z.undefined(),
      ),
    setAverageTemperatureExclusion: (id: string, exclude: boolean) =>
      apiRequest(
        { method: 'PUT', url: `/api/logical-devices/${id}/average-temperature-exclusion`, data: { exclude } },
        z.undefined(),
      ),
    reorderPriorities: (id: string, request: ReorderPrioritiesRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/logical-devices/${id}/source-priorities`, data: request },
        z.undefined(),
      ),
    rename: (id: string, request: RenameLogicalDeviceRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/logical-devices/${id}/name`, data: request },
        z.undefined(),
      ),
    assignRoom: (id: string, request: AssignRoomRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/logical-devices/${id}/room`, data: request },
        z.undefined(),
      ),
    getActiveSource: (id: string) =>
      apiRequest(
        { method: 'GET', url: `/api/logical-devices/${id}/active-source` },
        guidSchema.nullable(),
      ),
    remove: (id: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/logical-devices/${id}` },
        z.undefined(),
      ),
  },
  mergeSuggestions: {
    list: () =>
      apiRequest(
        { method: 'GET', url: '/api/merge-suggestions' },
        z.array(mergeSuggestionSchema),
      ),
    dismiss: (id: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/merge-suggestions/${id}` },
        z.undefined(),
      ),
  },
  locations: {
    updateMe: (payload: UpdateUserLocationRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/locations/me',
          data: payload,
        },
        z.undefined(),
      ),
    getMeLatest: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/locations/me/latest',
        },
        userLocationResponseSchema,
      ),
    getUsersLatest: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/locations/users/latest',
        },
        z.array(userLocationResponseSchema),
      ),
    getMyDevicesLatest: () =>
      apiRequest(
        {
          method: 'GET',
          url: '/api/locations/me/devices/latest',
        },
        z.array(userLocationResponseSchema),
      ),
    getUserLatest: (userId: string, reporter?: PresenceReporter) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/locations/user/${userId}/latest${reporterQuery(reporter, '?')}`,
        },
        userLocationResponseSchema,
      ),
    getUserHistory: (userId: string, hours: number, reporter?: PresenceReporter) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/locations/user/${userId}/history?from=${new Date(Date.now() - hours * 3600 * 1000).toISOString()}&limit=${LOCATION_HISTORY_LIMIT}${reporterQuery(reporter, '&')}`,
        },
        z.array(userLocationResponseSchema),
      ),
    getMyHistory: (hours: number, reporter?: PresenceReporter) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/locations/me/history?from=${new Date(Date.now() - hours * 3600 * 1000).toISOString()}&limit=${LOCATION_HISTORY_LIMIT}${reporterQuery(reporter, '&')}`,
        },
        z.array(userLocationResponseSchema),
      ),
    getMeLatestForReporter: (reporter?: PresenceReporter) =>
      apiRequest(
        {
          method: 'GET',
          url: `/api/locations/me/latest${reporterQuery(reporter, '?')}`,
        },
        userLocationResponseSchema,
      ),
  },
  utility: {
    meters: {
      list: (signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: '/api/utility/meters',
          },
          z.array(utilityMeterResponseSchema),
          signal,
        ),
      get: (meterId: string, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: `/api/utility/meters/${meterId}`,
          },
          utilityMeterResponseSchema,
          signal,
        ),
      create: (payload: CreateUtilityMeterRequest) =>
        apiRequest(
          {
            method: 'POST',
            url: '/api/utility/meters',
            data: payload,
          },
          utilityMeterResponseSchema,
        ),
      update: (meterId: string, payload: UpdateUtilityMeterRequest) =>
        apiRequest(
          {
            method: 'PUT',
            url: `/api/utility/meters/${meterId}`,
            data: payload,
          },
          utilityMeterResponseSchema,
        ),
      delete: (meterId: string) =>
        apiRequest(
          {
            method: 'DELETE',
            url: `/api/utility/meters/${meterId}`,
          },
          z.undefined(),
        ),
      getAvailableProperties: (signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: '/api/utility/meters/available-properties',
          },
          z.array(availableMeterPropertyResponseSchema),
          signal,
        ),
      mainDevices: (signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: '/api/utility/meters/main-devices',
          },
          mainMeterDevicesResponseSchema,
          signal,
        ),
    },
    tariffs: {
      list: (signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: '/api/utility/tariffs',
          },
          z.array(tariffPlanSummaryResponseSchema),
          signal,
        ),
      get: (planId: string, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: `/api/utility/tariffs/${planId}`,
          },
          tariffPlanResponseSchema,
          signal,
        ),
      create: (payload: CreateTariffPlanRequest) =>
        apiRequest(
          {
            method: 'POST',
            url: '/api/utility/tariffs',
            data: payload,
          },
          tariffPlanResponseSchema,
        ),
      update: (planId: string, payload: UpdateTariffPlanRequest) =>
        apiRequest(
          {
            method: 'PUT',
            url: `/api/utility/tariffs/${planId}`,
            data: payload,
          },
          tariffPlanResponseSchema,
        ),
      delete: (planId: string) =>
        apiRequest(
          {
            method: 'DELETE',
            url: `/api/utility/tariffs/${planId}`,
          },
          z.undefined(),
        ),
      duplicate: (planId: string) =>
        apiRequest(
          {
            method: 'POST',
            url: `/api/utility/tariffs/${planId}/duplicate`,
          },
          tariffPlanResponseSchema,
        ),
      upsertVariable: (planId: string, variableId: string | null, payload: UpsertTariffVariableRequest) =>
        apiRequest(
          {
            method: 'PUT',
            url: withSegment(`/api/utility/tariffs/${planId}/variables`, variableId),
            data: payload,
          },
          tariffVariableResponseSchema,
        ),
      deleteVariable: (planId: string, variableId: string) =>
        apiRequest(
          {
            method: 'DELETE',
            url: `/api/utility/tariffs/${planId}/variables/${variableId}`,
          },
          z.undefined(),
        ),
      upsertFormula: (planId: string, payload: UpsertTariffFormulaRequest) =>
        apiRequest(
          {
            method: 'PUT',
            url: `/api/utility/tariffs/${planId}/formula`,
            data: payload,
          },
          tariffFormulaResponseSchema,
        ),
      upsertComponent: (planId: string, componentId: string | null, payload: UpsertTariffComponentRequest) =>
        apiRequest(
          {
            method: componentId ? 'PUT' : 'POST',
            url: withSegment(`/api/utility/tariffs/${planId}/components`, componentId),
            data: payload,
          },
          tariffComponentResponseSchema,
        ),
      deleteComponent: (planId: string, componentId: string) =>
        apiRequest(
          {
            method: 'DELETE',
            url: `/api/utility/tariffs/${planId}/components/${componentId}`,
          },
          z.undefined(),
        ),
      upsertRule: (planId: string, variableId: string, ruleId: string | null, payload: UpsertScheduledCoefficientRuleRequest) =>
        apiRequest(
          {
            method: ruleId ? 'PUT' : 'POST',
            url: withSegment(`/api/utility/tariffs/${planId}/variables/${variableId}/rules`, ruleId),
            data: payload,
          },
          scheduledCoefficientRuleResponseSchema,
        ),
      deleteRule: (planId: string, variableId: string, ruleId: string) =>
        apiRequest(
          {
            method: 'DELETE',
            url: `/api/utility/tariffs/${planId}/variables/${variableId}/rules/${ruleId}`,
          },
          z.undefined(),
        ),
      validateFormula: (payload: ValidateFormulaRequest) =>
        apiRequest(
          {
            method: 'POST',
            url: '/api/utility/tariffs/validate-formula',
            data: payload,
          },
          validateFormulaResponseSchema,
        ),
    },
    preview: {
      manual: (payload: ManualFormulaPreviewRequest) =>
        apiRequest(
          {
            method: 'POST',
            url: '/api/utility/preview/manual',
            data: payload,
          },
          manualFormulaPreviewResponseSchema,
        ),
      historical: (payload: HistoricalSensorPreviewRequest) =>
        apiRequest(
          {
            method: 'POST',
            url: '/api/utility/preview/historical',
            data: payload,
          },
          historicalSensorPreviewResponseSchema,
        ),
    },
    aggregation: {
      homeUse: (params: { fromUtc: string; toUtc: string }, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: '/api/utility/home-use',
            params,
          },
          homeUseResponseSchema,
          signal,
        ),
      get: (payload: UtilityAggregationRequest, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'POST',
            url: '/api/utility/aggregation',
            data: payload,
          },
          utilityAggregationResponseSchema,
          signal,
        ),
    },
  },
  resourceIndexes: {
    getIndexes: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/resource-indexes' },
        z
          .array(z.unknown())
          .transform((arr) => arr as import('../contracts/generated/dashboards').ResourceIndex[]),
        signal,
      ),
    addIndex: (req: import('../contracts/generated/dashboards').AddResourceIndexRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/resource-indexes', data: req },
        z.unknown().transform((v) => v as import('../contracts/generated/dashboards').ResourceIndex),
      ),
    updateIndex: (
      id: string,
      req: import('../contracts/generated/dashboards').UpdateResourceIndexRequest,
    ) =>
      apiRequest(
        { method: 'PATCH', url: `/api/resource-indexes/${id}`, data: req },
        z.unknown().transform((v) => v as import('../contracts/generated/dashboards').ResourceIndex),
      ),
    deleteIndex: (id: string) =>
      apiRequest({ method: 'DELETE', url: `/api/resource-indexes/${id}` }, z.undefined()),
    syncIndex: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/resource-indexes/${id}/sync`, data: {} },
        z.undefined(),
      ),
  },
  repositoryCredentials: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/repository-credentials' },
        z.array(repositoryCredentialSchema),
        signal,
      ),
    create: (req: CreateRepositoryCredentialRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/repository-credentials', data: req },
        repositoryCredentialSchema,
      ),
    remove: (id: string) =>
      apiRequest({ method: 'DELETE', url: `/api/repository-credentials/${id}` }, z.undefined()),
  },
  blueprints: {
    getRepositories: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/blueprints/repositories' },
        z.array(blueprintRepositorySchema),
        signal,
      ),
    addRepository: (req: AddBlueprintRepositoryRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/blueprints/repositories', data: req },
        blueprintRepositorySchema,
      ),
    deleteRepository: (id: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/blueprints/repositories/${id}` },
        z.undefined(),
      ),
    updateRepository: (id: string, req: UpdateBlueprintRepositoryRequest) =>
      apiRequest(
        { method: 'PATCH', url: `/api/blueprints/repositories/${id}`, data: req },
        blueprintRepositorySchema,
      ),
    syncRepository: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/blueprints/repositories/${id}/sync`, data: {} },
        z.undefined(),
      ),
    listBlueprints: (params?: { tag?: string; repoId?: string; trust?: string; search?: string }, signal?: AbortSignal) => {
      const qs = new URLSearchParams()
      if (params?.tag) qs.set('tag', params.tag)
      if (params?.repoId) qs.set('repoId', params.repoId)
      if (params?.trust) qs.set('trust', params.trust)
      if (params?.search) qs.set('search', params.search)
      const query = qs.toString()
      return apiRequest(
        { method: 'GET', url: withQuery('/api/blueprints', query) },
        z.array(blueprintSummarySchema),
        signal,
      )
    },
    getBlueprintDetails: (repoId: string, blueprintId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/blueprints/${repoId}/${encodeURIComponent(blueprintId)}` },
        blueprintDetailsSchema,
        signal,
      ),
    installBlueprintWithInputs: (repoId: string, blueprintId: string, req: InstallBlueprintWithInputsRequest) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/blueprints/${repoId}/${encodeURIComponent(blueprintId)}/install-with-inputs`,
          data: req,
        },
        installBlueprintResponseSchema,
      ),
    getUpdates: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/blueprints/updates' },
        z.array(updateAvailableSchema),
        signal,
      ),
    listInstallations: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/blueprint-installations' },
        z.array(blueprintInstallationSchema),
        signal,
      ),
    getInstallation: (installationId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/blueprint-installations/${installationId}` },
        blueprintInstallationSchema,
        signal,
      ),
    updateInstallation: (installationId: string, approveScripts?: boolean, discardDraft?: boolean) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/blueprint-installations/${installationId}/update${blueprintRerenderQuery(approveScripts, discardDraft)}`,
          data: {},
        },
        updateBlueprintResultSchema,
      ),
    getBindingErrors: (installationId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/blueprint-installations/${installationId}/binding-errors` },
        z.array(bindingErrorSchema),
        signal,
      ),
    repairInstallation: (installationId: string, req: RepairInstallationRequest, approveScripts?: boolean, discardDraft?: boolean) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/blueprint-installations/${installationId}/repair${blueprintRerenderQuery(approveScripts, discardDraft)}`,
          data: req,
        },
        blueprintInstallationSchema,
      ),
    validateAllInstallations: () =>
      apiRequest(
        { method: 'POST', url: '/api/blueprint-installations/validate-all', data: {} },
        z.undefined(),
      ),
    listMarketplace: (params: { category?: string; repoId?: string; search?: string; hasRecentUpdates?: boolean; page?: number; pageSize?: number }, signal?: AbortSignal) => {
      const q = new URLSearchParams()
      if (params.category) q.set('category', params.category)
      if (params.repoId) q.set('repoId', params.repoId)
      if (params.search) q.set('search', params.search)
      if (params.hasRecentUpdates != null) q.set('hasRecentUpdates', String(params.hasRecentUpdates))
      if (params.page != null) q.set('page', String(params.page))
      if (params.pageSize != null) q.set('pageSize', String(params.pageSize))
      const qs = q.toString()
      return apiRequest(
        { method: 'GET', url: withQuery('/api/blueprints/marketplace', qs) },
        blueprintMarketplaceListSchema,
        signal,
      )
    },
    getMarketplaceDetail: (repoId: string, slug: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/blueprints/marketplace/${repoId}/${encodeURIComponent(slug)}` },
        blueprintMarketplaceDetailSchema,
        signal,
      ),
    getMarketplaceVersions: (repoId: string, slug: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/blueprints/marketplace/${repoId}/${encodeURIComponent(slug)}/versions` },
        z.array(blueprintVersionSchema),
        signal,
      ),
    installMarketplaceBlueprint: (repoId: string, slug: string, req: InstallBlueprintWithInputsRequest) =>
      apiRequest(
        { method: 'POST', url: `/api/blueprints/marketplace/${repoId}/${encodeURIComponent(slug)}/install`, data: req },
        installBlueprintResponseSchema,
      ),
    uninstallBlueprint: (repoId: string, slug: string, deleteWorkflow: boolean) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/blueprints/installed/${repoId}/${encodeURIComponent(slug)}?deleteWorkflow=${deleteWorkflow}`,
        },
        blueprintUninstallResponseSchema,
      ),
    rollbackMarketplaceBlueprint: (repoId: string, slug: string, req: BlueprintRollbackRequest, approveScripts?: boolean, discardDraft?: boolean) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/blueprints/marketplace/${repoId}/${encodeURIComponent(slug)}/rollback${blueprintRerenderQuery(approveScripts, discardDraft)}`,
          data: req,
        },
        blueprintRollbackResponseSchema,
      ),
    getInstalledBlueprints: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/blueprints/installed' },
        z.array(installedBlueprintSchema),
        signal,
      ),
  },
  widgets: {
    getRepositories: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/widgets/repositories' },
        z.array(z.unknown()).transform((arr) => arr as WidgetRepository[]),
        signal,
      ),
    addRepository: (req: AddWidgetRepositoryRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/widgets/repositories', data: req },
        z.unknown().transform((v) => v as WidgetRepository),
      ),
    deleteRepository: (id: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/widgets/repositories/${id}` },
        z.undefined(),
      ),
    updateRepository: (id: string, req: UpdateWidgetRepositoryRequest) =>
      apiRequest(
        { method: 'PATCH', url: `/api/widgets/repositories/${id}`, data: req },
        z.unknown().transform((v) => v as WidgetRepository),
      ),
    syncRepository: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/widgets/repositories/${id}/sync`, data: {} },
        z.undefined(),
      ),
    listWidgets: (params?: { tag?: string; repoId?: string; trust?: string; search?: string }, signal?: AbortSignal) => {
      const qs = new URLSearchParams()
      if (params?.tag) qs.set('tag', params.tag)
      if (params?.repoId) qs.set('repoId', params.repoId)
      if (params?.trust) qs.set('trust', params.trust)
      if (params?.search) qs.set('search', params.search)
      const query = qs.toString()
      return apiRequest(
        { method: 'GET', url: withQuery('/api/widgets/catalog', query) },
        z.array(z.unknown()).transform((arr) => arr as WidgetSummary[]),
        signal,
      )
    },
    getWidgetDetails: (repoId: string, widgetId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/widgets/${repoId}/${encodeURIComponent(widgetId)}` },
        z.unknown().transform((v) => v as WidgetDetails),
        signal,
      ),
    installWidget: (repoId: string, widgetId: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/widgets/${repoId}/${encodeURIComponent(widgetId)}/install`,
          data: {},
        },
        z.unknown().transform((v) => v as WidgetInstallation),
      ),
    getUpdates: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/widgets/updates' },
        z.array(z.unknown()).transform((arr) => arr as WidgetUpdateAvailable[]),
        signal,
      ),
    listGallery: (
      params?: {
        category?: string
        repoId?: string
        compatibility?: string
        search?: string
        page?: number
        pageSize?: number
      },
      signal?: AbortSignal,
    ) => {
      const qs = new URLSearchParams()
      if (params?.category) qs.set('category', params.category)
      if (params?.repoId) qs.set('repoId', params.repoId)
      if (params?.compatibility) qs.set('compatibility', params.compatibility)
      if (params?.search) qs.set('search', params.search)
      if (params?.page) qs.set('page', String(params.page))
      if (params?.pageSize) qs.set('pageSize', String(params.pageSize))
      const query = qs.toString()
      return apiRequest(
        { method: 'GET', url: withQuery('/api/widgets/gallery', query) },
        z.unknown().transform((v) => v as WidgetGalleryPage),
        signal,
      )
    },
    getGalleryDetail: (repoId: string, widgetId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/widgets/gallery/${repoId}/${encodeURIComponent(widgetId)}` },
        z.unknown().transform((v) => v as WidgetGalleryDetail),
        signal,
      ),
    createPreviewSession: (repoId: string, widgetId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/widgets/gallery/${repoId}/${encodeURIComponent(widgetId)}/preview`, data: {} },
        z.unknown().transform((v) => v as WidgetPreviewSession),
      ),
    endPreviewSession: (sessionId: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/widgets/gallery/preview/${sessionId}` },
        z.undefined(),
      ),
    installGalleryWidget: (repoId: string, widgetId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/widgets/gallery/${repoId}/${encodeURIComponent(widgetId)}/install`, data: {} },
        z.unknown().transform((v) => v as WidgetInstallation),
      ),
    getInstalled: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/widgets/installed' },
        z.array(z.unknown()).transform((arr) => arr as WidgetGalleryInstalled[]),
        signal,
      ),
    getInstalledChoices: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/widgets/installed/choices' },
        z.array(installedWidgetChoiceSchema),
        signal,
      ),
    getInstalledManifest: (installationId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/widgets/installed/${installationId}/manifest` },
        z.unknown(),
        signal,
      ),
    getInstalledCompatibility: (installationId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/widgets/installed/${installationId}/compatibility` },
        installedWidgetCompatibilitySchema,
        signal,
      ),
    updateInstalled: (installationId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/widgets/installed/${installationId}/update`, data: {} },
        z.unknown().transform((v) => v as WidgetInstallation),
      ),
    checkForUpdates: (installationId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/widgets/installed/${installationId}/check-updates`, data: {} },
        z.unknown().transform((v) => v as WidgetGalleryUpdateCheck),
      ),
    uninstallGalleryWidget: (installationId: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/widgets/installed/${installationId}` },
        z.undefined(),
      ),
  },
  pluginRepositories: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/plugins/repositories' },
        z.array(pluginRepositorySchema),
        signal,
      ),
    add: (req: AddPluginRepositoryRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/plugins/repositories', data: req },
        pluginRepositorySchema,
      ),
    remove: (id: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/plugins/repositories/${id}` },
        z.undefined(),
      ),
    sync: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/repositories/${id}/sync`, data: {} },
        z.undefined(),
      ),
    listReleases: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/repositories/${id}/releases` },
        z.array(pluginRepositoryReleaseSchema),
        signal,
      ),
    install: (id: string, req: InstallPluginFromRepositoryRequest) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/repositories/${id}/install`, data: req },
        installPluginFromRepositoryResponseSchema,
      ),
    setSigningKey: (id: string, req: SetPluginRepositorySigningKeyRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/plugins/repositories/${id}/signing-key`, data: req },
        pluginRepositorySchema,
      ),
  },
  pluginTrustedKeys: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/plugins/trusted-keys' },
        z.array(trustedSigningKeySchema),
        signal,
      ),
    trust: (req: TrustSigningKeyRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/plugins/trusted-keys', data: req },
        trustedSigningKeySchema,
      ),
    revoke: (id: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/plugins/trusted-keys/${id}` },
        trustedSigningKeySchema,
      ),
  },
  pluginPools: {
    list: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/plugins/pools' },
        z.array(pluginPoolResponseSchema),
        signal,
      ),
    details: (poolId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/pools/${encodeURIComponent(poolId)}/details` },
        pluginPoolDetailsResponseSchema,
        signal,
      ),
    deploy: (req: PluginPoolDeployRequest) =>
      apiRequest({ method: 'POST', url: '/api/plugins/pools', data: req }, pluginPoolResponseSchema),
    change: (poolId: string, req: PluginPoolUpdateRequest) =>
      apiRequest(
        { method: 'PATCH', url: `/api/plugins/pools/${encodeURIComponent(poolId)}`, data: req },
        z.undefined(),
      ),
    rotateToken: (poolId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/pools/${encodeURIComponent(poolId)}/token` },
        z.undefined(),
      ),
    spread: (poolId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/pools/${encodeURIComponent(poolId)}/spread` },
        pluginPoolSpreadResponseSchema,
      ),
    remove: (poolId: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/plugins/pools/${encodeURIComponent(poolId)}` },
        z.undefined(),
      ),
    assign: (poolId: string, pluginTypeId: string) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/plugins/pools/${encodeURIComponent(poolId)}/types/${encodeURIComponent(pluginTypeId)}`,
        },
        z.undefined(),
      ),
    setDefault: (poolId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/pools/${encodeURIComponent(poolId)}/default` },
        z.undefined(),
      ),
    clearDefault: (poolId: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/plugins/pools/${encodeURIComponent(poolId)}/default` },
        z.undefined(),
      ),
    updatePreview: async (signal?: AbortSignal) =>
      (await apiRequest(
        { method: 'GET', url: '/api/plugins/pools/update' },
        pluginPoolsUpdatePreviewResponseSchema.or(z.undefined()),
        signal,
      )) ?? null,
    update: (req: PluginPoolsUpdateRequest) =>
      apiRequest({ method: 'POST', url: '/api/plugins/pools/update', data: req }, pluginPoolsUpdateStartedResponseSchema),
    listUnplaced: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/plugins/pools/unplaced' },
        z.array(pluginPoolTypeResponseSchema),
        signal,
      ),
  },
  workloads: {
    installPreview: {
      consent: (
        body: { repositoryId: string; version: string; parameters?: Record<string, string | null> },
        signal?: AbortSignal,
      ) =>
        apiRequest(
          { method: 'POST', url: '/api/workloads/install-preview/consent', data: body },
          workloadConsentPreviewResponseSchema,
          signal,
        ),
      preflight: (
        body: {
          repositoryId: string
          version: string
          provider: WorkloadProvider
          parameters?: Record<string, string | null>
        },
        signal?: AbortSignal,
      ) =>
        apiRequest(
          { method: 'POST', url: '/api/workloads/install-preview/preflight', data: body },
          workloadPreflightPreviewResponseSchema,
          signal,
        ),
    },
    consentRenewal: {
      get: (pluginTypeId: string, signal?: AbortSignal) =>
        apiRequest(
          { method: 'GET', url: `/api/workloads/consent/${encodeURIComponent(pluginTypeId)}` },
          workloadConsentRenewalResponseSchema,
          signal,
        ),
      renew: (pluginTypeId: string, body: WorkloadConsentRenewalRequest) =>
        apiRequest(
          { method: 'POST', url: `/api/workloads/consent/${encodeURIComponent(pluginTypeId)}`, data: body },
          workloadConsentRenewalResponseSchema,
        ),
    },
    nodeInventory: (node?: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: withQuery('/api/workloads/node-inventory', node ? `node=${encodeURIComponent(node)}` : ''),
        },
        workloadNodeInventoryResponseSchema,
        signal,
      ),
    networkAttachments: {
      list: (signal?: AbortSignal) =>
        apiRequest(
          { method: 'GET', url: '/api/workloads/network-attachments' },
          workloadNetworkAttachmentListResponseSchema,
          signal,
        ),
    },
    deviceDiscovery: (acknowledged: boolean) =>
      apiRequest(
        { method: 'POST', url: '/api/workloads/device-discovery', data: { acknowledged } },
        workloadDeviceDiscoveryResponseSchema,
      ),
    retainedVolumes: Object.assign(
      (moduleId: string, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: `/api/workloads/retained-volumes?pluginTypeId=${encodeURIComponent(moduleId)}`,
          },
          retainedVolumeListResponseSchema,
          signal,
        ),
      {
        listAll: (signal?: AbortSignal) =>
          apiRequest(
            { method: 'GET', url: '/api/workloads/retained-volumes' },
            retainedVolumeListResponseSchema,
            signal,
          ),
        purge: (id: string) =>
          apiRequest(
            { method: 'POST', url: `/api/workloads/retained-volumes/${id}/purge` },
            retainedVolumePurgeResponseSchema,
          ),
        reattach: (id: string) =>
          apiRequest(
            { method: 'POST', url: `/api/workloads/retained-volumes/${id}/reattach` },
            z.undefined(),
          ),
      },
    ),
    orchestratorSettings: {
      get: (signal?: AbortSignal) =>
        apiRequest(
          { method: 'GET', url: '/api/integrations/workload-orchestrator' },
          workloadSettingsResponseSchema,
          signal,
        ),
      saveProvider: (provider: WorkloadProvider, entry: WorkloadProviderEntry) =>
        apiRequest(
          {
            method: 'PUT',
            url: `/api/integrations/workload-orchestrator/providers/${encodeURIComponent(provider)}`,
            data: entry,
          },
          workloadSettingsResponseSchema,
        ),
      saveSelection: (selection: WorkloadOrchestratorConfig) =>
        apiRequest(
          { method: 'PUT', url: '/api/integrations/workload-orchestrator/selection', data: selection },
          workloadSettingsResponseSchema,
        ),
      setReconciliationPaused: (paused: boolean) =>
        apiRequest(
          {
            method: 'PUT',
            url: '/api/integrations/workload-orchestrator/reconciliation-paused',
            data: { paused },
          },
          workloadSettingsResponseSchema,
        ),
      test: (body?: { provider?: WorkloadProvider }) =>
        apiRequest(
          {
            method: 'POST',
            url: `/api/integrations/workload-orchestrator/test${
              body?.provider ? `?provider=${encodeURIComponent(body.provider)}` : ''
            }`,
          },
          workloadProviderProbeResultSchema,
        ),
      gatewayStatus: (signal?: AbortSignal) =>
        apiRequest(
          { method: 'GET', url: '/api/integrations/workload-orchestrator/gateway-status' },
          workloadGatewayStatusResponseSchema,
          signal,
        ),
    },
    orphans: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/workloads/orphans' }, workloadOrphanListSchema, signal),
    purgeOrphan: (instanceId: string, acknowledgeForeignInstallation = false) =>
      apiRequest(
        {
          method: 'DELETE',
          url: `/api/workloads/orphans/${encodeURIComponent(instanceId)}${
            acknowledgeForeignInstallation ? '?acknowledgeForeignInstallation=true' : ''
          }`,
        },
        workloadOrphanPurgeResultSchema,
      ),
    list: (moduleInstanceId?: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: withQuery('/api/workloads', moduleInstanceId ? `pluginInstanceId=${encodeURIComponent(moduleInstanceId)}` : ''),
        },
        workloadInstanceListResponseSchema,
        signal,
      ),
    detail: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}` },
        workloadInstanceDetailResponseSchema,
        signal,
      ),
    pendingSecretReferences: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}/references/pending` },
        workloadReferenceRolloutPendingResponseSchema,
        signal,
      ),
    logs: (
      id: string,
      options?: { tailLines?: number; previous?: boolean; replica?: string },
      signal?: AbortSignal,
    ) => {
      const search = new URLSearchParams()
      if (options?.tailLines !== undefined) search.set('tailLines', String(options.tailLines))
      if (options?.previous !== undefined) search.set('previous', String(options.previous))
      if (options?.replica !== undefined) search.set('replica', options.replica)
      const qs = search.toString()
      return apiRequest(
        { method: 'GET', url: withQuery(`/api/workloads/${id}/logs`, qs) },
        workloadLogsResponseSchema,
        signal,
      )
    },
    volumes: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}/volumes` },
        workloadVolumeStatusResponseSchema,
        signal,
      ),
    resizeVolume: (id: string, volumeId: string, body: SetWorkloadVolumeSizeRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/workloads/${id}/volumes/${encodeURIComponent(volumeId)}/size`,
          data: body,
        },
        workloadVolumeResizeResponseSchema,
      ),
    resources: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}/resources` },
        workloadResourcesResponseSchema,
        signal,
      ),
    setResources: (id: string, body: SetWorkloadResourcesRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/workloads/${id}/resources`, data: body },
        workloadResourcesResponseSchema,
      ),
    restart: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/restart` },
        workloadInstanceCommandResponseSchema,
      ),
    redeploy: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/redeploy` },
        workloadInstanceCommandResponseSchema,
      ),
    forgetAvailability: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}/forget` },
        workloadForgetAvailabilityResponseSchema,
        signal,
      ),
    forget: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/forget` },
        workloadForgetResponseSchema,
      ),
    scan: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/scan` },
        workloadInstanceCommandResponseSchema,
      ),
    pause: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/pause` },
        workloadInstanceCommandResponseSchema,
      ),
    resume: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/resume` },
        workloadInstanceCommandResponseSchema,
      ),
    setObserveOnly: (id: string, observeOnly: boolean) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/observe-only`, data: { observeOnly } },
        workloadInstanceCommandResponseSchema,
      ),
    updateParameters: (id: string, body: WorkloadParameterEditRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/workloads/${id}/parameters`, data: body },
        z.undefined(),
      ),
    approveCurrentSecretReferences: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/references/approve` },
        z.undefined(),
      ),
    rotateToken: (id: string) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/rotate-token` },
        workloadTokenRotateResponseSchema,
      ),
    artifacts: (id: string, options: { format: string }, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}/artifacts?${new URLSearchParams({ format: options.format }).toString()}` },
        workloadArtifactResponseSchema,
        signal,
      ),
    revealArtifacts: (id: string, options: { format: string }) =>
      apiRequest(
        { method: 'POST', url: `/api/workloads/${id}/artifacts/reveal?${new URLSearchParams({ format: options.format }).toString()}` },
        workloadArtifactResponseSchema,
      ),
    sessionDiagnostics: (id: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/workloads/${id}/session-diagnostics` },
        workloadSessionDiagnosticsResponseSchema,
        signal,
      ),
    relocate: {
      plan: (id: string, body: RelocateRequest) =>
        apiRequest(
          { method: 'POST', url: `/api/workloads/${id}/relocate/plan`, data: body },
          relocatePlanResponseSchema,
        ),
      execute: (id: string, body: RelocateExecuteRequest) =>
        apiRequest(
          { method: 'POST', url: `/api/workloads/${id}/relocate/execute`, data: body },
          relocateExecuteResponseSchema,
        ),
    },
    adoption: {
      detect: (signal?: AbortSignal) =>
        apiRequest(
          { method: 'GET', url: '/api/workloads/adoption' },
          z.array(adoptionCandidateSchema),
          signal,
        ),
      adopt: (instanceLabel: string, evidence: AdoptWorkloadRequest) =>
        apiRequest(
          {
            method: 'POST',
            url: `/api/workloads/adoption/${encodeURIComponent(instanceLabel)}/adopt`,
            data: evidence,
          },
          adoptionResultSchema,
        ),
    },
    updates: {
      preview: (
        params: { moduleInstanceId: string; toVersion: string },
        signal?: AbortSignal,
      ) => {
        const search = new URLSearchParams()
        search.set('pluginInstanceId', params.moduleInstanceId)
        search.set('toVersion', params.toVersion)
        return apiRequest(
          { method: 'GET', url: `/api/workloads/updates/preview?${search.toString()}` },
          workloadUpdateDiffResponseSchema,
          signal,
        )
      },
      list: (moduleInstanceId: string, signal?: AbortSignal) =>
        apiRequest(
          {
            method: 'GET',
            url: `/api/workloads/updates?pluginInstanceId=${encodeURIComponent(moduleInstanceId)}`,
          },
          workloadUpdateStatusResponseSchema,
          signal,
        ),
      detail: (intentId: string, signal?: AbortSignal) =>
        apiRequest(
          { method: 'GET', url: `/api/workloads/updates/${intentId}` },
          workloadUpdateIntentDetailResponseSchema,
          signal,
        ),
      parked: async (moduleInstanceId: string, signal?: AbortSignal) =>
        (await apiRequest(
          {
            method: 'GET',
            url: `/api/workloads/updates/parked?pluginInstanceId=${encodeURIComponent(moduleInstanceId)}`,
          },
          workloadUpdateParkedResponseSchema.nullish(),
          signal,
        )) ?? null,
      abandon: (intentId: string, signal?: AbortSignal) =>
        apiRequest(
          { method: 'POST', url: `/api/workloads/updates/${intentId}/abandon` },
          workloadUpdateAbandonResponseSchema,
          signal,
        ),
    },
  },
  pluginMarketplace: {
    search: (params: PluginMarketplaceSearchParams, signal?: AbortSignal) => {
      const search = new URLSearchParams()
      if (params.q) search.set('q', params.q)
      if (params.capability) for (const c of params.capability) search.append('capability', c)
      if (params.author) search.set('author', params.author)
      if (params.sort) search.set('sort', params.sort)
      if (params.page) search.set('page', params.page.toString())
      if (params.pageSize) search.set('pageSize', params.pageSize.toString())
      const qs = search.toString()
      return apiRequest(
        { method: 'GET', url: withQuery('/api/plugins/marketplace/search', qs) },
        pluginMarketplaceSearchResponseSchema,
        signal,
      )
    },
    detail: (repositoryId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/marketplace/${repositoryId}` },
        pluginMarketplaceDetailSchema,
        signal,
      ),
    getAutoUpdate: (pluginTypeId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}/auto-update` },
        autoUpdateSubscriptionSchema.nullish().transform((subscription) => subscription ?? null),
        signal,
      ),
    setAutoUpdate: (pluginTypeId: string, req: SetAutoUpdateModeRequest) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}/auto-update`, data: req },
        autoUpdateSubscriptionSchema,
      ),
    approveAutoUpdate: (pluginTypeId: string, version: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}/auto-update/approve`, data: { version } satisfies ResolveParkedAutoUpdateRequest },
        autoUpdateSubscriptionSchema,
      ),
    rejectAutoUpdate: (pluginTypeId: string, version: string) =>
      apiRequest(
        { method: 'POST', url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}/auto-update/reject`, data: { version } satisfies ResolveParkedAutoUpdateRequest },
        autoUpdateSubscriptionSchema,
      ),
  },
  pluginPermissions: {
    get: (pluginTypeId: string, signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}/permissions` },
        pluginPermissionsResponseSchema,
        signal,
      ),
    update: (pluginTypeId: string, req: UpdatePluginPermissionsRequest) =>
      apiRequest(
        { method: 'PUT', url: `/api/plugins/types/${encodeURIComponent(pluginTypeId)}/permissions`, data: req },
        pluginPermissionsResponseSchema,
      ),
  },
  expressions: {
    preview: (payload: ExpressionPreviewRequest, signal?: AbortSignal) =>
      apiRequest(
        { method: 'POST', url: '/api/expressions/preview', data: payload },
        expressionPreviewResponseSchema,
        signal,
      ),
    getContextSchema: (scope?: string, signal?: AbortSignal) =>
      apiRequest(
        {
          method: 'GET',
          url: withQuery('/api/expressions/context-schema', scope ? `scope=${encodeURIComponent(scope)}` : ''),
        },
        expressionContextSchemaResponseSchema,
        signal,
      ),
  },
  discovery: {
    getCandidates: (params?: { type?: string; dismissed?: boolean }, signal?: AbortSignal) => {
      const searchParams = new URLSearchParams()
      if (params?.type) searchParams.set('type', params.type)
      if (params?.dismissed !== undefined) searchParams.set('dismissed', String(params.dismissed))
      const query = searchParams.toString()
      return apiRequest(
        {
          method: 'GET',
          url: withQuery('/api/discovery/candidates', query),
        },
        z.array(discoveryCandidateResponseSchema),
        signal,
      )
    },
    dismissCandidate: (id: string) =>
      apiRequest(
        {
          method: 'POST',
          url: `/api/discovery/candidates/${id}/dismiss`,
        },
        z.undefined(),
      ),
    triggerScan: () =>
      apiRequest(
        {
          method: 'POST',
          url: '/api/discovery/scan',
        },
        discoveryScanResponseSchema,
      ),
  },
  repairs: {
    startRepairFlow: (issueId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/alerts/${issueId}/repair/start` },
        repairFlowStartResponseSchema,
      ),
    submitRepairFlow: (issueId: string, flowId: string, payload: RepairFlowSubmitRequest) =>
      submitWhilePluginLoads(() =>
        apiRequest(
          { method: 'POST', url: `/api/alerts/${issueId}/repair/${flowId}/submit`, data: payload },
          repairFlowSubmitResponseSchema,
        ),
      ),
    abortRepairFlow: (issueId: string, flowId: string) =>
      apiRequest(
        { method: 'POST', url: `/api/alerts/${issueId}/repair/${flowId}/abort` },
        z.undefined(),
      ),
  },
  home: {
    get: (signal?: AbortSignal) =>
      apiRequest({ method: 'GET', url: '/api/home' }, homeResponseSchema, signal),
    updateLocation: (payload: { latitude: number; longitude: number; radiusMeters: number }) =>
      apiRequest({ method: 'PUT', url: '/api/home/location', data: payload }, homeResponseSchema),
    updateSettings: (payload: UpdateHomeSettingsRequest) =>
      apiRequest({ method: 'PUT', url: '/api/home/settings', data: payload }, homeResponseSchema),
    seedDemoContent: () =>
      apiRequest(
        { method: 'POST', url: '/api/home/demo-content' },
        demoContentSeedStatusResponseSchema,
      ),
    getLatestDemoContentRun: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/home/demo-content/latest' },
        demoContentSeedStatusResponseSchema,
        signal,
      ),
  },
  storage: {
    getBackend: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/admin/storage' },
        objectStorageBackendStateSchema,
        signal,
      ),
    getMigration: (signal?: AbortSignal) =>
      apiRequest(
        { method: 'GET', url: '/api/admin/storage/migration' },
        objectStorageMigrationStateSchema,
        signal,
      ),
    addProvider: (payload: SaveObjectStorageProviderRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/admin/storage/providers', data: saveObjectStorageProviderRequestSchema.parse(payload) },
        objectStorageProviderSchema,
      ),
    updateProvider: (name: string, payload: SaveObjectStorageProviderRequest) =>
      apiRequest(
        {
          method: 'PUT',
          url: `/api/admin/storage/providers/${encodeURIComponent(name)}`,
          data: saveObjectStorageProviderRequestSchema.parse(payload),
        },
        objectStorageProviderSchema,
      ),
    removeProvider: (name: string) =>
      apiRequest(
        { method: 'DELETE', url: `/api/admin/storage/providers/${encodeURIComponent(name)}` },
        z.undefined(),
      ),
    switchBackend: (payload: SwitchBackendRequest) =>
      apiRequest(
        { method: 'POST', url: '/api/admin/storage/switch', data: payload },
        switchBackendResultSchema,
      ),
    purgeOldBackend: () =>
      apiRequest(
        { method: 'POST', url: '/api/admin/storage/purge-old-backend' },
        purgeResultSchema,
      ),
    abortMigration: () =>
      apiRequest(
        { method: 'POST', url: '/api/admin/storage/migration/abort' },
        objectStorageMigrationStateSchema,
      ),
  },
}
export { apiClient as api }
