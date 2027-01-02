import type { RotationFilter } from '../features/devices/dial'
import { changedBy, type ChangeMark } from './changedBy'

const DEVICE_PARTS = ['DeviceSource', 'Room', 'PluginInstance'] as const
const DEVICES = ['Device', ...DEVICE_PARTS] as const
const PLUGINS = ['PluginType', 'PluginInstance', 'PluginPool'] as const
const DASHBOARD_TARGETS = ['Device', 'Helper'] as const
const REFERENCED = ['Workflow', 'Device', 'Helper', 'Scene', 'DeviceFinding', 'Geofence'] as const
const MATTER = ['Setting', 'Workload', 'MatterExposure'] as const

const device = (id: string): ChangeMark => ({ kind: 'Device', id })
const workflow = (id: string): ChangeMark => ({ kind: 'Workflow', id })
const access = (id: string): ChangeMark => ({ kind: 'Access', id })

export const queryKeys = {
  alertsAll: ['alerts'] as const,
  alerts: (filter: object = {}) => changedBy(['alerts', filter] as const, 'Alert'),
  alertDelivery: changedBy(['alert-delivery'] as const, 'Setting', 'PluginInstance'),
  alertsBubble: changedBy(['alerts', 'bubble'] as const, 'Alert'),
  systemStatus: changedBy(['system', 'status'] as const, 'Alert'),
  systemBackgroundWork: ['system', 'background-work'] as const,
  systemReplicaLogs: (replicaId: string) => ['system', 'replica-logs', replicaId] as const,
  modelFindingsForObject: (objectType: string, objectId: string) => changedBy(['model-findings', 'object', objectType, objectId] as const, 'DeviceFinding'),
  modelFindingsForDevice: (deviceId: string) => changedBy(['model-findings', 'device', deviceId] as const, 'DeviceFinding'),
  deviceModelEvents: (deviceId: string) => ['model-events', deviceId] as const,
  rediscoveryJob: (deviceSourceId: string, jobId: string) => ['rediscovery-jobs', deviceSourceId, jobId] as const,
  auth: {
    me: ['auth', 'me'] as const,
    loginOptions: changedBy(['auth', 'login-options'] as const, 'Setting'),
    oidcProviders: changedBy(['auth', 'oidc-providers'] as const, 'Setting'),
    twoFaStatus: changedBy(['auth', '2fa', 'status'] as const, 'User'),
    webAuthnCredentials: changedBy(['auth', '2fa', 'webauthn', 'credentials'] as const, 'User'),
  },
  personalAccessTokens: {
    list: changedBy(['personal-access-tokens'] as const, 'Token'),
    assignablePermissions: ['personal-access-token-permissions'] as const,
  },
  userPreferences: {
    me: changedBy(['users', 'me', 'preferences'] as const, 'Preferences'),
  },
  onboarding: {
    status: changedBy(['onboarding-status'] as const, 'Onboarding', 'Home', 'Room', 'Device'),
    demoPreflight: changedBy(['onboarding-demo-preflight'] as const, 'Home', 'Room', 'Device', 'Workload', ...PLUGINS),
  },
  demoContentLatest: ['demo-content-latest'] as const,
  rooms: changedBy(['rooms'] as const, 'Room', 'Device', 'Meter'),
  home: changedBy(['home'] as const, 'Home'),
  categories: ['categories'] as const,
  device: (deviceId: string) => ['devices', deviceId] as const,
  deviceAreaLabels: (deviceId: string) => changedBy(['devices', deviceId, 'area-labels'] as const, device(deviceId)),
  typedDevices: changedBy(['typed-devices'] as const, ...DEVICES),
  typedDevice: (deviceId: string) => changedBy(['typed-devices', deviceId] as const, device(deviceId), ...DEVICE_PARTS),
  physicalDevices: changedBy(['physical-devices'] as const, ...DEVICES),
  physicalDevice: (deviceSourceId: string) => changedBy(['physical-devices', deviceSourceId] as const, ...DEVICES),
  physicalDeviceRemovalNotices: (deviceSourceId: string) => changedBy(['physical-devices', deviceSourceId, 'removal-notices'] as const, 'PluginInstance'),
  cameraStreamInfo: (deviceId: string) => ['devices', deviceId, 'camera', 'stream-info'] as const,
  deviceHistory: (deviceId: string, metricName?: string) =>
    ['devices', deviceId, 'history', metricName ?? 'all'] as const,
  users: changedBy(['admin', 'users'] as const, 'User', 'Access'),
  roles: changedBy(['admin', 'roles'] as const, 'Access'),
  permissions: ['admin', 'permissions'] as const,
  userDeviceAccess: (userId: string) => changedBy(['admin', 'users', userId, 'device-access'] as const, access(userId), 'Device', 'Room'),
  adminUserTokens: (userId: string) => changedBy(['admin', 'users', userId, 'tokens'] as const, { kind: 'Token', id: userId }),
  adminUserSignInMethods: (userId: string) => changedBy(['admin', 'users', userId, 'sign-in-methods'] as const, { kind: 'User', id: userId }),
  userDeviceTimeWindows: (userId: string, deviceId: string) =>
    changedBy(['admin', 'users', userId, 'device-access', deviceId, 'time-windows'] as const, access(userId)),
  userSceneAccess: (userId: string) => changedBy(['admin', 'users', userId, 'scene-access'] as const, access(userId), 'Scene'),
  userSceneTimeWindows: (userId: string, sceneId: string) =>
    changedBy(['admin', 'users', userId, 'scene-access', sceneId, 'time-windows'] as const, access(userId)),
  audit: ['admin', 'audit'] as const,
  adminAudit: (filter: object) => ['admin', 'audit', filter] as const,
  adminAuditFacets: (filter: object) => ['admin', 'audit', 'facets', filter] as const,
  egress: {
    allowlist: changedBy(['admin', 'egress', 'allowlist'] as const, 'Egress'),
  },
  egressBlocked: (filter: object) => ['admin', 'egress', 'blocked', filter] as const,
  integrations: changedBy(['integrations'] as const, 'Setting', 'PluginInstance', 'Workload'),
  integrationHealth: changedBy(['integrations', 'health'] as const, 'Setting', 'PluginInstance', 'Workload'),
  applications: {
    all: ['applications'] as const,
    types: changedBy(['applications', 'types'] as const, 'PluginType', 'ResourceIndex'),
    list: changedBy(['applications', 'list'] as const, 'Workload', 'PluginPool'),
  },
  matterBridge: {
    status: changedBy(['integrations', 'matter-bridge', 'status'] as const, ...MATTER),
    identity: changedBy(['integrations', 'matter-bridge', 'identity'] as const, 'Setting', 'Workload'),
    devices: changedBy(['integrations', 'matter-bridge', 'devices'] as const, ...MATTER, 'Device', 'Room'),
    scenes: changedBy(['integrations', 'matter-bridge', 'scenes'] as const, ...MATTER, 'Scene'),
  },
  mediaPlane: {
    status: changedBy(['admin', 'media-plane', 'status'] as const, 'Setting', 'Workload'),
    cameras: changedBy(['admin', 'media-plane', 'cameras'] as const, 'Setting', 'Device', 'Room'),
    viewerStats: (window: string) => ['admin', 'media-plane', 'viewer-stats', window] as const,
    hardware: ['admin', 'media-plane', 'hardware'] as const,
  },
  storage: {
    backend: changedBy(['admin', 'storage', 'backend'] as const, 'ObjectStorage', 'Setting'),
    migration: changedBy(['admin', 'storage', 'migration'] as const, 'ObjectStorage'),
  },
  dashboards: {
    personal: changedBy(['dashboards', 'personal'] as const, 'Preferences', ...DASHBOARD_TARGETS),
    shared: changedBy(['dashboards', 'shared'] as const, 'Dashboard', 'Preferences', ...DASHBOARD_TARGETS),
    tabs: changedBy(['dashboards', 'tabs'] as const, 'Dashboard', 'Preferences'),
  },
  pluginTypes: changedBy(['plugins', 'types'] as const, 'PluginType', 'PluginInstance', 'PluginRepository'),
  pluginNavigation: changedBy(['plugins', 'navigation'] as const, 'PluginType', 'PluginInstance'),
  pluginOperations: changedBy(['plugins', 'operations'] as const, 'PluginType'),
  pluginInstances: changedBy(['plugins', 'instances'] as const, ...PLUGINS),
  pluginInstanceRemovalNotice: (instanceId: string) => changedBy(['plugins', 'removal-notice', instanceId] as const, 'PluginInstance', 'Workload'),
  pluginInstance: (instanceId: string) => changedBy(['plugins', 'instances', instanceId] as const, { kind: 'PluginInstance', id: instanceId }, 'PluginType', 'PluginPool'),
  pluginDiagnosticsView: (instanceId: string) =>
    changedBy(['plugins', 'instances', instanceId, 'diagnostics-view'] as const, { kind: 'PluginInstance', id: instanceId }),
  pluginView: (instanceId: string, viewId: string) =>
    changedBy(['plugins', 'instances', instanceId, 'views', viewId] as const, { kind: 'PluginInstance', id: instanceId }),
  pluginDiagnosticsIframeAllowlist: changedBy(['plugins', 'diagnostics', 'iframe-allowlist'] as const, 'Setting'),
  automations: changedBy(['automations'] as const, 'Automation', ...REFERENCED),
  webhooks: changedBy(['webhooks'] as const, 'Automation'),
  automation: (id: string) => changedBy(['automations', id] as const, { kind: 'Automation', id }, ...REFERENCED),
  automationExecutions: (id: string) => ['automations', id, 'executions'] as const,
  automationExecution: (id: string, executionId: string) =>
    ['automations', id, 'executions', executionId] as const,
  automationFolders: changedBy(['automation-folders'] as const, 'AutomationFolder'),
  workflows: changedBy(['workflows'] as const, 'Workflow', 'Device', 'Helper', 'Scene'),
  workflowScriptHolders: changedBy(['workflows', 'script-holders'] as const, 'Workflow'),
  workflow: (id: string) => changedBy(['workflows', id] as const, workflow(id)),
  workflowVersions: (id: string) => changedBy(['workflows', id, 'versions'] as const, workflow(id)),
  workflowVersion: (id: string, versionNumber: number) => ['workflows', id, 'versions', versionNumber] as const,
  workflowDiff: (id: string, versionA: number, versionB: number) => ['workflows', id, 'diff', versionA, versionB] as const,
  expressionContextSchema: (scope: string) => changedBy(['expression-context-schema', scope] as const, 'Device', 'DeviceSource', 'Helper'),
  workflowExecutions: (id: string) => ['workflows', id, 'executions'] as const,
  workflowActiveRuns: (id: string) => ['workflows', id, 'active-runs'] as const,
  workflowExecution: (id: string, executionId: string) =>
    ['workflows', id, 'executions', executionId] as const,
  workflowExecutionReplay: (id: string, executionId: string) =>
    ['workflows', id, 'executions', executionId, 'replay'] as const,
  workflowBlocks: changedBy(['workflow-blocks'] as const, 'PluginType', 'PluginInstance'),
  workflowPortTypes: changedBy(['workflow-port-types'] as const, 'PluginType', 'PluginInstance'),
  workflowScriptingMetadata: changedBy(['workflow-scripting-metadata'] as const, 'PluginType', 'PluginInstance'),
  triggerTypes: changedBy(['trigger-types'] as const, 'PluginType', 'PluginInstance'),
  deviceEvents: (deviceId?: string | null, limit?: number, rotations?: RotationFilter) =>
    ['device-events', deviceId ?? null, limit ?? null, rotations ?? null] as const,
  geofences: changedBy(['geofences'] as const, 'Geofence'),
  geofence: (id: string) => changedBy(['geofences', id] as const, { kind: 'Geofence', id }),
  babyMonitorProfiles: changedBy(['baby-monitor', 'profiles'] as const, 'BabyMonitor', 'Device', 'User'),
  babyMonitorLiveSessions: (profileId: string) => ['baby-monitor', 'live-sessions', profileId] as const,
  babyMonitorCandidates: (cameraDeviceId: string) => changedBy(['baby-monitor', 'candidates', cameraDeviceId] as const, 'Device'),
  babyMonitorSoundClasses: (cameraDeviceId: string) => ['baby-monitor', 'sound-classes', cameraDeviceId] as const,
  locations: {
    usersLatest: ['locations', 'users', 'latest'] as const,
    meLatest: ['locations', 'me', 'latest'] as const,
    myDevicesLatest: ['locations', 'me', 'devices', 'latest'] as const,
    userLatest: (userId: string) => ['locations', 'user', userId, 'latest'] as const,
    userHistory: (userId: string, hours: number) =>
      ['locations', 'user', userId, 'history', hours] as const,
    myHistory: (hours: number) => ['locations', 'me', 'history', hours] as const,
  },
  helpersAll: changedBy(['helpers'] as const, 'Helper', 'Device'),
  helpers: (deviceId?: string | null) => changedBy(['helpers', deviceId ?? null] as const, 'Helper', 'Device'),
  helper: (id: string) => changedBy(['helpers', 'detail', id] as const, { kind: 'Helper', id }, 'Device'),
  scenes: changedBy(['scenes'] as const, 'Scene', 'Device', 'DeviceFinding'),
  scene: (id: string) => changedBy(['scenes', id] as const, { kind: 'Scene', id }, 'Device', 'DeviceFinding'),
  weather: (lat: number, lng: number) => ['weather', lat, lng] as const,
  analyticsProperties: changedBy(['analytics', 'properties'] as const, 'Device', 'DeviceSource'),
  analyticsChart: (lastHours: number, series: readonly object[]) => ['analytics', 'chart', lastHours, series] as const,
  analyticsStatistics: (lastHours: number, series: readonly object[], metrics: readonly string[]) =>
    ['analytics', 'statistics', lastHours, series, metrics] as const,
  logicalDevices: {
    list: (filter: { roomId?: string | null; deviceType?: string | null; searchTerm?: string | null; pageIndex?: number; pageSize?: number }) =>
      changedBy(['logical-devices', filter] as const, ...DEVICES),
    detail: (id: string) => changedBy(['logical-devices', id] as const, device(id), ...DEVICE_PARTS),
    activeSource: (id: string) => changedBy(['logical-devices', id, 'active-source'] as const, device(id), 'DeviceSource'),
    removalNotices: (id: string) => changedBy(['logical-devices', id, 'removal-notices'] as const, device(id), 'PluginInstance'),
  },
  dependents: (object: string, id: string) => changedBy(['dependents', object, id] as const, 'Automation', 'Workflow', 'Dashboard', 'Preferences'),
  discoveryCandidates: (params?: { type?: string; dismissed?: boolean }) =>
    changedBy(['discovery', 'candidates', params ?? {}] as const, 'DiscoveredCandidate'),
  mergeSuggestions: changedBy(['merge-suggestions'] as const, 'MergeSuggestion', 'Device', 'Room'),
  blueprintRepositories: changedBy(['blueprint-repositories'] as const, 'Blueprint'),
  resourceIndexes: changedBy(['resource-indexes'] as const, 'ResourceIndex'),
  repositoryCredentials: changedBy(['repository-credentials'] as const, 'RepositoryCredential'),
  blueprints: (params?: { tag?: string; repoId?: string; trust?: string; search?: string }) =>
    changedBy(['blueprints', params ?? {}] as const, 'Blueprint'),
  blueprintDetails: (repoId: string, blueprintId: string) =>
    changedBy(['blueprints', repoId, blueprintId] as const, 'Blueprint'),
  blueprintUpdates: changedBy(['blueprints', 'updates'] as const, 'Blueprint'),
  blueprintInstallations: changedBy(['blueprint-installations'] as const, 'Blueprint', 'Workflow'),
  blueprintInstallation: (installationId: string) =>
    changedBy(['blueprint-installations', installationId] as const, 'Blueprint', 'Workflow'),
  blueprintBindingErrors: (installationId: string) =>
    changedBy(['blueprint-installations', installationId, 'binding-errors'] as const, 'Blueprint', 'Workflow', 'Device'),
  blueprintMarketplace: (params?: { category?: string; repoId?: string; search?: string; hasRecentUpdates?: boolean; page?: number }) =>
    changedBy(['blueprint-marketplace', params ?? {}] as const, 'Blueprint'),
  blueprintMarketplaceDetail: (repoId: string, slug: string) =>
    changedBy(['blueprint-marketplace', repoId, slug] as const, 'Blueprint'),
  blueprintMarketplaceVersions: (repoId: string, slug: string) =>
    changedBy(['blueprint-marketplace', repoId, slug, 'versions'] as const, 'Blueprint'),
  installedBlueprints: changedBy(['installed-blueprints'] as const, 'Blueprint', 'Workflow'),
  widgetRepositories: changedBy(['widget-repositories'] as const, 'Widget'),
  widgets: (params?: { tag?: string; repoId?: string; trust?: string; search?: string }) =>
    changedBy(['widgets', params ?? {}] as const, 'Widget'),
  widgetDetails: (repoId: string, widgetId: string) =>
    changedBy(['widgets', repoId, widgetId] as const, 'Widget'),
  widgetUpdates: changedBy(['widgets', 'updates'] as const, 'Widget'),
  widgetGallery: (params?: Record<string, unknown>) =>
    changedBy(['widgets', 'gallery', params ?? {}] as const, 'Widget'),
  widgetGalleryDetail: (repoId: string, widgetId: string) =>
    changedBy(['widgets', 'gallery', repoId, widgetId] as const, 'Widget'),
  widgetInstalled: changedBy(['widgets', 'installed'] as const, 'Widget'),
  widgetInstalledChoices: changedBy(['widgets', 'installed', 'choices'] as const, 'Widget'),
  widgetInstalledManifest: (installationId: string) => changedBy(['widgets', 'installed', installationId, 'manifest'] as const, 'Widget'),
  widgetInstalledCompatibility: (installationId: string) =>
    changedBy(['widgets', 'installed', installationId, 'compatibility'] as const, 'Widget'),
  pluginRepositories: changedBy(['plugin-repositories'] as const, 'PluginRepository', 'PluginType'),
  pluginTrustedKeys: changedBy(['plugin-trusted-keys'] as const, 'TrustedKey'),
  pluginPools: changedBy(['plugin-pools'] as const, ...PLUGINS, 'Workload'),
  pluginPoolsUnplaced: changedBy(['plugin-pools', 'unplaced'] as const, ...PLUGINS, 'Workload'),
  pluginPoolsUpdate: changedBy(['plugin-pools', 'update'] as const, ...PLUGINS, 'Workload'),
  pluginPoolDetails: (poolId: string) => changedBy(['plugin-pools', 'details', poolId] as const, ...PLUGINS, 'Workload'),
  pluginRepositoryReleases: (repositoryId: string) => changedBy(['plugin-repositories', repositoryId, 'releases'] as const, { kind: 'PluginRepository', id: repositoryId }, 'PluginType', 'PluginPool'),
  pluginMarketplace: changedBy(['plugin-marketplace'] as const, 'PluginRepository', 'PluginType'),
  pluginMarketplaceSearch: (params: Record<string, unknown>) => changedBy(['plugin-marketplace', 'search', params] as const, 'PluginRepository', 'PluginType'),
  pluginMarketplaceDetail: (repositoryId: string) => changedBy(['plugin-marketplace', 'detail', repositoryId] as const, 'PluginRepository', 'PluginType', 'PluginInstance'),
  pluginAutoUpdate: (pluginTypeId: string) => changedBy(['plugin-marketplace', 'auto-update', pluginTypeId] as const, 'PluginType'),
  pluginPermissions: (pluginTypeId: string) => changedBy(['plugins', 'types', pluginTypeId, 'permissions'] as const, 'PluginType'),
  workflowExecutionStates: (params?: Record<string, unknown>) =>
    ['workflow-execution-states', params ?? {}] as const,
  workflowExecutionState: (executionId: string) =>
    ['workflow-execution-states', executionId] as const,
  utility: {
    tariffs: changedBy(['utility', 'tariffs'] as const, 'Tariff'),
    tariff: (id: string) => changedBy(['utility', 'tariffs', id] as const, { kind: 'Tariff', id }),
    meters: changedBy(['utility', 'meters'] as const, 'Meter', 'Device', 'DeviceSource', 'Room'),
    mainMeterDevices: changedBy(['utility', 'meters', 'main-devices'] as const, 'Meter', 'Device', 'DeviceSource'),
    homeUse: (timeZone: string) => changedBy(['utility', 'meters', 'home-use', timeZone] as const, 'Meter', 'Device', 'DeviceSource'),
    availableProperties: changedBy(['utility', 'available-properties'] as const, 'Device', 'DeviceSource'),
    aggregation: changedBy(['utility', 'aggregation'] as const, 'Tariff', 'Meter'),
    aggregationOf: (request: object) => changedBy(['utility', 'aggregation', request] as const, 'Tariff', 'Meter'),
  },
  admin: {
    pluginReloadPreview: (instanceId: string) =>
      changedBy(['plugin-reload-preview', instanceId] as const, { kind: 'PluginInstance', id: instanceId }),
    pluginInstance: (instanceId: string) =>
      changedBy(['plugin-instance', instanceId] as const, { kind: 'PluginInstance', id: instanceId }),
  },
  secretStoredValues: changedBy(['secrets', 'stored-values'] as const, 'PluginInstance', 'Setting', 'ObjectStorage', 'Workload'),
  webhookInvocations: (webhookId: string) => ['webhookInvocations', webhookId] as const,
}
