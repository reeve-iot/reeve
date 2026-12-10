export const featureKeys = {
  egress: 'egress',
  oidc: 'oidc',
  home: 'home',
  objectStorage: 'object-storage',
  capabilities: 'capabilities',
  indexes: 'indexes',
  trustedKeys: 'trusted-keys',
  mediaPlane: 'media-plane',
  workloadProviders: 'workload-providers',
  workloadOrchestrator: 'workload-orchestrator',
  pluginPools: 'plugin-pools',
} as const

export type FeatureKey = (typeof featureKeys)[keyof typeof featureKeys]
