import { changedBy } from '../../lib/changedBy'

export const workloadQueryKeys = {
  all: ['workloads'] as const,
  list: (moduleInstanceId?: string) =>
    moduleInstanceId ? (changedBy(['workloads', 'list', moduleInstanceId] as const, 'Workload')) : (changedBy(['workloads', 'list'] as const, 'Workload')),
  detail: (id: string) => changedBy(['workloads', 'detail', id] as const, 'Workload'),
  forgetAvailability: (id: string) => changedBy(['workloads', 'forget-availability', id] as const, 'Workload'),
  logs: (id: string, ...view: readonly (string | null)[]) => changedBy(['workloads', 'logs', id, ...view] as const, 'Workload'),
  volumes: (id: string) => changedBy(['workloads', 'volumes', id] as const, 'Workload'),
  resources: (id: string) => changedBy(['workloads', 'resources', id] as const, 'Workload'),
  installPreview: ['workloads', 'install-preview'] as const,
  networkAttachments: changedBy(['workloads', 'network-attachments'] as const, 'Workload'),
  nodeInventory: (node?: string) =>
    node ? (changedBy(['workloads', 'node-inventory', node] as const, 'Workload')) : (changedBy(['workloads', 'node-inventory'] as const, 'Workload')),
  consentRenewal: (pluginTypeId: string) => changedBy(['workloads', 'consent-renewal', pluginTypeId] as const, 'Workload', 'PluginType'),
  retainedVolumes: (moduleId: string) => changedBy(['workloads', 'retained-volumes', moduleId] as const, 'Workload'),
  retainedVolumesAll: changedBy(['workloads', 'retained-volumes', 'all'] as const, 'Workload'),
  orchestratorSettings: changedBy(['workloads', 'orchestrator-settings'] as const, 'Setting', 'Workload'),
  gatewayStatus: changedBy(['workloads', 'gateway-status'] as const, 'Workload'),
  adoption: changedBy(['workloads', 'adoption'] as const, 'Workload'),
  artifacts: (id: string, format: string) => changedBy(['workloads', 'artifacts', id, format] as const, 'Workload'),
  orphans: changedBy(['workloads', 'orphans'] as const, 'Workload'),
  sessionDiagnostics: (id: string) => changedBy(['workloads', 'session-diagnostics', id] as const, 'Workload'),
  updates: ['workloads', 'updates'] as const,
  updatesList: (moduleInstanceId: string) => changedBy(['workloads', 'updates', 'list', moduleInstanceId] as const, 'Workload', 'PluginType'),
  updateDetail: (intentId: string) => changedBy(['workloads', 'updates', 'detail', intentId] as const, 'Workload'),
  updatePreview: (moduleInstanceId: string, toVersion: string) =>
    changedBy(['workloads', 'updates', 'preview', moduleInstanceId, toVersion] as const, 'Workload'),
  updatesParked: (moduleInstanceId: string) => changedBy(['workloads', 'updates', 'parked', moduleInstanceId] as const, 'Workload', 'PluginType'),
} as const
