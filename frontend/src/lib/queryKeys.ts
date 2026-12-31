import type { RotationFilter } from '../features/devices/dial'

export const queryKeys = {
  alertsAll: ['alerts'] as const,
  alerts: (filter: object = {}) => ['alerts', filter] as const,
  alertDelivery: ['alert-delivery'] as const,
  alertsBubble: ['alerts', 'bubble'] as const,
  systemStatus: ['system', 'status'] as const,
  systemBackgroundWork: ['system', 'background-work'] as const,
  systemReplicaLogs: (replicaId: string) => ['system', 'replica-logs', replicaId] as const,
  modelFindingsForObject: (objectType: string, objectId: string) => ['model-findings', 'object', objectType, objectId] as const,
  modelFindingsForDevice: (deviceId: string) => ['model-findings', 'device', deviceId] as const,
  deviceModelEvents: (deviceId: string) => ['model-events', deviceId] as const,
  rediscoveryJob: (deviceSourceId: string, jobId: string) => ['rediscovery-jobs', deviceSourceId, jobId] as const,
  auth: {
    me: ['auth', 'me'] as const,
    loginOptions: ['auth', 'login-options'] as const,
    oidcProviders: ['auth', 'oidc-providers'] as const,
    twoFaStatus: ['auth', '2fa', 'status'] as const,
    webAuthnCredentials: ['auth', '2fa', 'webauthn', 'credentials'] as const,
  },
  personalAccessTokens: {
    list: ['personal-access-tokens'] as const,
    assignablePermissions: ['personal-access-token-permissions'] as const,
  },
  userPreferences: {
    me: ['users', 'me', 'preferences'] as const,
  },
  onboarding: {
    status: ['onboarding-status'] as const,
    demoPreflight: ['onboarding-demo-preflight'] as const,
  },
  demoContentLatest: ['demo-content-latest'] as const,
  rooms: ['rooms'] as const,
  home: ['home'] as const,
  categories: ['categories'] as const,
  device: (deviceId: string) => ['devices', deviceId] as const,
  deviceAreaLabels: (deviceId: string) => ['devices', deviceId, 'area-labels'] as const,
  typedDevices: ['typed-devices'] as const,
  typedDevice: (deviceId: string) => ['typed-devices', deviceId] as const,
  typedDevicesBulk: (deviceIds: readonly string[]) => ['typed-devices', 'bulk', ...deviceIds] as const,
  physicalDevices: ['physical-devices'] as const,
  physicalDevice: (deviceSourceId: string) => ['physical-devices', deviceSourceId] as const,
  physicalDeviceRemovalNotices: (deviceSourceId: string) => ['physical-devices', deviceSourceId, 'removal-notices'] as const,
  cameraStreamInfo: (deviceId: string) => ['devices', deviceId, 'camera', 'stream-info'] as const,
  deviceHistory: (deviceId: string, metricName?: string) =>
    ['devices', deviceId, 'history', metricName ?? 'all'] as const,
  users: ['admin', 'users'] as const,
  roles: ['admin', 'roles'] as const,
  permissions: ['admin', 'permissions'] as const,
  userDeviceAccess: (userId: string) => ['admin', 'users', userId, 'device-access'] as const,
  adminUserTokens: (userId: string) => ['admin', 'users', userId, 'tokens'] as const,
  adminUserSignInMethods: (userId: string) => ['admin', 'users', userId, 'sign-in-methods'] as const,
  userDeviceTimeWindows: (userId: string, deviceId: string) =>
    ['admin', 'users', userId, 'device-access', deviceId, 'time-windows'] as const,
  userSceneAccess: (userId: string) => ['admin', 'users', userId, 'scene-access'] as const,
  userSceneTimeWindows: (userId: string, sceneId: string) =>
    ['admin', 'users', userId, 'scene-access', sceneId, 'time-windows'] as const,
  audit: ['admin', 'audit'] as const,
  adminAudit: (filter: object) => ['admin', 'audit', filter] as const,
  adminAuditFacets: (filter: object) => ['admin', 'audit', 'facets', filter] as const,
  egress: {
    allowlist: ['admin', 'egress', 'allowlist'] as const,
  },
  egressBlocked: (filter: object) => ['admin', 'egress', 'blocked', filter] as const,
  integrations: ['integrations'] as const,
  integrationHealth: ['integrations', 'health'] as const,
  applications: {
    all: ['applications'] as const,
    types: ['applications', 'types'] as const,
    list: ['applications', 'list'] as const,
  },
  matterBridge: {
    status: ['integrations', 'matter-bridge', 'status'] as const,
    identity: ['integrations', 'matter-bridge', 'identity'] as const,
    devices: ['integrations', 'matter-bridge', 'devices'] as const,
    scenes: ['integrations', 'matter-bridge', 'scenes'] as const,
  },
  mediaPlane: {
    status: ['admin', 'media-plane', 'status'] as const,
    cameras: ['admin', 'media-plane', 'cameras'] as const,
    viewerStats: (window: string) => ['admin', 'media-plane', 'viewer-stats', window] as const,
    hardware: ['admin', 'media-plane', 'hardware'] as const,
  },
  storage: {
    backend: ['admin', 'storage', 'backend'] as const,
    migration: ['admin', 'storage', 'migration'] as const,
  },
  dashboards: {
    personal: ['dashboards', 'personal'] as const,
    shared: ['dashboards', 'shared'] as const,
    tabs: ['dashboards', 'tabs'] as const,
  },
  pluginTypes: ['plugins', 'types'] as const,
  pluginNavigation: ['plugins', 'navigation'] as const,
  pluginOperations: ['plugins', 'operations'] as const,
  pluginInstances: ['plugins', 'instances'] as const,
  pluginInstanceRemovalNotice: (instanceId: string) => ['plugins', 'removal-notice', instanceId] as const,
  pluginInstance: (instanceId: string) => ['plugins', 'instances', instanceId] as const,
  pluginDiagnosticsView: (instanceId: string) =>
    ['plugins', 'instances', instanceId, 'diagnostics-view'] as const,
  pluginView: (instanceId: string, viewId: string) =>
    ['plugins', 'instances', instanceId, 'views', viewId] as const,
  pluginDiagnosticsIframeAllowlist: ['plugins', 'diagnostics', 'iframe-allowlist'] as const,
  automations: ['automations'] as const,
  webhooks: ['webhooks'] as const,
  automation: (id: string) => ['automations', id] as const,
  automationExecutions: (id: string) => ['automations', id, 'executions'] as const,
  automationExecution: (id: string, executionId: string) =>
    ['automations', id, 'executions', executionId] as const,
  automationFolders: ['automation-folders'] as const,
  workflows: ['workflows'] as const,
  workflowScriptHolders: ['workflows', 'script-holders'] as const,
  workflow: (id: string) => ['workflows', id] as const,
  workflowVersions: (id: string) => ['workflows', id, 'versions'] as const,
  workflowVersion: (id: string, versionNumber: number) => ['workflows', id, 'versions', versionNumber] as const,
  workflowDiff: (id: string, versionA: number, versionB: number) => ['workflows', id, 'diff', versionA, versionB] as const,
  expressionContextSchema: (scope: string) => ['expression-context-schema', scope] as const,
  workflowExecutions: (id: string) => ['workflows', id, 'executions'] as const,
  workflowActiveRuns: (id: string) => ['workflows', id, 'active-runs'] as const,
  workflowExecution: (id: string, executionId: string) =>
    ['workflows', id, 'executions', executionId] as const,
  workflowExecutionReplay: (id: string, executionId: string) =>
    ['workflows', id, 'executions', executionId, 'replay'] as const,
  workflowBlocks: ['workflow-blocks'] as const,
  workflowPortTypes: ['workflow-port-types'] as const,
  workflowScriptingMetadata: ['workflow-scripting-metadata'] as const,
  triggerTypes: ['trigger-types'] as const,
  deviceEvents: (deviceId?: string | null, limit?: number, rotations?: RotationFilter) =>
    ['device-events', deviceId ?? null, limit ?? null, rotations ?? null] as const,
  geofences: ['geofences'] as const,
  geofence: (id: string) => ['geofences', id] as const,
  babyMonitorProfiles: ['baby-monitor', 'profiles'] as const,
  babyMonitorLiveSessions: (profileId: string) => ['baby-monitor', 'live-sessions', profileId] as const,
  babyMonitorCandidates: (cameraDeviceId: string) => ['baby-monitor', 'candidates', cameraDeviceId] as const,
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
  helpersAll: ['helpers'] as const,
  helpers: (deviceId?: string | null) => ['helpers', deviceId ?? null] as const,
  helper: (id: string) => ['helpers', 'detail', id] as const,
  helpersReadingDevice: (deviceId: string) => ['helpers', 'reading-device', deviceId] as const,
  scenes: ['scenes'] as const,
  scene: (id: string) => ['scenes', id] as const,
  weather: (lat: number, lng: number) => ['weather', lat, lng] as const,
  analyticsProperties: ['analytics', 'properties'] as const,
  analyticsChart: (widgetId: string, timeRangeHours: number, seriesFingerprint: string) =>
    ['analytics', 'chart', widgetId, timeRangeHours, seriesFingerprint] as const,
  analyticsStatistics: (widgetId: string, timeRangeHours: number, seriesFingerprint: string, metricsFingerprint: string) =>
    ['analytics', 'statistics', widgetId, timeRangeHours, seriesFingerprint, metricsFingerprint] as const,
  logicalDevices: {
    list: (filter: { roomId?: string | null; deviceType?: string | null; searchTerm?: string | null; pageIndex?: number; pageSize?: number }) =>
      ['logical-devices', filter] as const,
    detail: (id: string) => ['logical-devices', id] as const,
    activeSource: (id: string) => ['logical-devices', id, 'active-source'] as const,
    removalNotices: (id: string) => ['logical-devices', id, 'removal-notices'] as const,
  },
  discoveryCandidates: (params?: { type?: string; dismissed?: boolean }) =>
    ['discovery', 'candidates', params ?? {}] as const,
  mergeSuggestions: ['merge-suggestions'] as const,
  blueprintRepositories: ['blueprint-repositories'] as const,
  resourceIndexes: ['resource-indexes'] as const,
  repositoryCredentials: ['repository-credentials'] as const,
  blueprints: (params?: { tag?: string; repoId?: string; trust?: string; search?: string }) =>
    ['blueprints', params ?? {}] as const,
  blueprintDetails: (repoId: string, blueprintId: string) =>
    ['blueprints', repoId, blueprintId] as const,
  blueprintUpdates: ['blueprints', 'updates'] as const,
  blueprintInstallations: ['blueprint-installations'] as const,
  blueprintInstallation: (installationId: string) =>
    ['blueprint-installations', installationId] as const,
  blueprintBindingErrors: (installationId: string) =>
    ['blueprint-installations', installationId, 'binding-errors'] as const,
  blueprintMarketplace: (params?: { category?: string; repoId?: string; search?: string; hasRecentUpdates?: boolean; page?: number }) =>
    ['blueprint-marketplace', params ?? {}] as const,
  blueprintMarketplaceDetail: (repoId: string, slug: string) =>
    ['blueprint-marketplace', repoId, slug] as const,
  blueprintMarketplaceVersions: (repoId: string, slug: string) =>
    ['blueprint-marketplace', repoId, slug, 'versions'] as const,
  installedBlueprints: ['installed-blueprints'] as const,
  widgetRepositories: ['widget-repositories'] as const,
  widgets: (params?: { tag?: string; repoId?: string; trust?: string; search?: string }) =>
    ['widgets', params ?? {}] as const,
  widgetDetails: (repoId: string, widgetId: string) =>
    ['widgets', repoId, widgetId] as const,
  widgetUpdates: ['widgets', 'updates'] as const,
  widgetGallery: (params?: Record<string, unknown>) =>
    ['widgets', 'gallery', params ?? {}] as const,
  widgetGalleryDetail: (repoId: string, widgetId: string) =>
    ['widgets', 'gallery', repoId, widgetId] as const,
  widgetInstalled: ['widgets', 'installed'] as const,
  widgetInstalledChoices: ['widgets', 'installed', 'choices'] as const,
  widgetInstalledManifest: (installationId: string) => ['widgets', 'installed', installationId, 'manifest'] as const,
  pluginRepositories: ['plugin-repositories'] as const,
  pluginTrustedKeys: ['plugin-trusted-keys'] as const,
  pluginPools: ['plugin-pools'] as const,
  pluginPoolsUnplaced: ['plugin-pools', 'unplaced'] as const,
  pluginPoolsUpdate: ['plugin-pools', 'update'] as const,
  pluginPoolDetails: (poolId: string) => ['plugin-pools', 'details', poolId] as const,
  pluginRepositoryReleases: (repositoryId: string) => ['plugin-repositories', repositoryId, 'releases'] as const,
  pluginMarketplace: ['plugin-marketplace'] as const,
  pluginMarketplaceSearch: (params: Record<string, unknown>) => ['plugin-marketplace', 'search', params] as const,
  pluginMarketplaceDetail: (repositoryId: string) => ['plugin-marketplace', 'detail', repositoryId] as const,
  pluginAutoUpdate: (pluginTypeId: string) => ['plugin-marketplace', 'auto-update', pluginTypeId] as const,
  pluginPermissions: (pluginTypeId: string) => ['plugins', 'types', pluginTypeId, 'permissions'] as const,
  workflowExecutionStates: (params?: Record<string, unknown>) =>
    ['workflow-execution-states', params ?? {}] as const,
  workflowExecutionState: (executionId: string) =>
    ['workflow-execution-states', executionId] as const,
  utility: {
    tariffs: ['utility', 'tariffs'] as const,
    tariff: (id: string) => ['utility', 'tariffs', id] as const,
    meters: ['utility', 'meters'] as const,
    mainMeterDevices: ['utility', 'meters', 'main-devices'] as const,
    availableProperties: ['utility', 'available-properties'] as const,
  },
  admin: {
    pluginReloadPreview: (instanceId: string) => ['plugin-reload-preview', instanceId] as const,
    pluginInstance: (instanceId: string) => ['plugin-instance', instanceId] as const,
  },
  webhookInvocations: (webhookId: string) => ['webhookInvocations', webhookId] as const,
}
