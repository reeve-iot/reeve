export const workloadQueryKeys = {
  all: ['workloads'] as const,
  list: (moduleInstanceId?: string) =>
    moduleInstanceId ? (['workloads', 'list', moduleInstanceId] as const) : (['workloads', 'list'] as const),
  detail: (id: string) => ['workloads', 'detail', id] as const,
  forgetAvailability: (id: string) => ['workloads', 'forget-availability', id] as const,
  logs: (id: string) => ['workloads', 'logs', id] as const,
  volumes: (id: string) => ['workloads', 'volumes', id] as const,
  resources: (id: string) => ['workloads', 'resources', id] as const,
  installPreview: ['workloads', 'install-preview'] as const,
  networkAttachments: ['workloads', 'network-attachments'] as const,
  nodeInventory: (node?: string) =>
    node ? (['workloads', 'node-inventory', node] as const) : (['workloads', 'node-inventory'] as const),
  consentRenewal: (pluginTypeId: string) => ['workloads', 'consent-renewal', pluginTypeId] as const,
  retainedVolumes: (moduleId: string) => ['workloads', 'retained-volumes', moduleId] as const,
  retainedVolumesAll: ['workloads', 'retained-volumes', 'all'] as const,
  orchestratorSettings: ['workloads', 'orchestrator-settings'] as const,
  gatewayStatus: ['workloads', 'gateway-status'] as const,
  adoption: ['workloads', 'adoption'] as const,
  artifacts: (id: string) => ['workloads', 'artifacts', id] as const,
  sessionDiagnostics: (id: string) => ['workloads', 'session-diagnostics', id] as const,
  updates: ['workloads', 'updates'] as const,
  updatesList: (moduleInstanceId: string) => ['workloads', 'updates', 'list', moduleInstanceId] as const,
  updateDetail: (intentId: string) => ['workloads', 'updates', 'detail', intentId] as const,
  updatePreview: (moduleInstanceId: string, toVersion: string) =>
    ['workloads', 'updates', 'preview', moduleInstanceId, toVersion] as const,
  updatesParked: (moduleInstanceId: string) => ['workloads', 'updates', 'parked', moduleInstanceId] as const,
} as const
