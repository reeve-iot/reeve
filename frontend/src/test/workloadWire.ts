import { workloadNetworkAttachmentSchema, type WorkloadNetworkAttachment } from '../contracts/generated/workloads'

type Wire = Record<string, unknown>

export function consentProjectionWire(over: Wire = {}): Wire {
  return {
    workloadId: 'coordinator',
    imageRef: 'ghcr.io/acme/coordinator:1.0.0',
    imageDigest: null,
    registryHost: 'ghcr.io',
    crossRegistry: false,
    privileges: [],
    volumes: [],
    authorDisplayName: null,
    authorDescription: null,
    authorMdnsJustification: null,
    unsupportedPodPatch: null,
    dangerousPointers: [],
    requiresApprove: false,
    reservedParameters: [],
    ...over,
  }
}

export function consentPreviewWire(over: Wire = {}): Wire {
  return {
    ok: true,
    error: null,
    repositoryId: '11111111-1111-1111-1111-111111111111',
    version: '1.0.0',
    pluginTypeId: null,
    provider: null,
    requiresApprove: false,
    workloads: [],
    ...over,
  }
}

export function providerInfoWire(over: Wire = {}): Wire {
  return { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {}, ...over }
}

export function orchestratorSettingsWire(over: Wire = {}): Wire {
  return {
    provider: null,
    providers: {},
    allowUnpinnedImages: false,
    mirrors: [],
    reconciliationPaused: false,
    ...over,
  }
}

export function orchestratorResponseWire(over: Wire = {}): Wire {
  return {
    settings: orchestratorSettingsWire(),
    effectiveProvider: 'kubernetes',
    autoDetected: true,
    providers: [providerInfoWire()],
    workloadProviders: { providers: {} },
    workloadOrchestrator: orchestratorConfigWire(),
    reconciliationPaused: false,
    ...over,
  }
}

export function orchestratorConfigWire(over: Wire = {}): Wire {
  return { provider: null, allowUnpinnedImages: false, mirrors: [], ...over }
}

export function probeResultWire(over: Wire = {}): Wire {
  return {
    provider: 'kubernetes',
    probeAvailable: true,
    message: null,
    canListNodes: null,
    storageClasses: null,
    psaEnforcementLabels: null,
    apiServerReachable: null,
    connectionFailed: null,
    dockerApiVersion: null,
    registryPullAuthResult: null,
    gatewayReachable: null,
    webSocketUpgradeSupported: null,
    warnings: null,
    ...over,
  }
}

export function workloadInstanceWire(over: Wire = {}): Wire {
  return {
    id: '88888888-8888-8888-8888-888888888888',
    pluginInstanceId: '77777777-7777-7777-7777-777777777777',
    pluginTypeId: 'acme/coordinator',
    workloadId: 'coordinator',
    kind: null,
    provider: 'kubernetes',
    state: 'Healthy',
    stateReason: 'HealthObserved',
    stateMessage: null,
    provisioningPercent: null,
    desiredSpecHash: null,
    appliedSpecHash: null,
    observeOnly: false,
    restartCount: 0,
    lastHealthyAtUtc: null,
    resolvedParameters: {},
    ...over,
  }
}

export function networkAttachmentWire(name: string, over: Wire = {}): WorkloadNetworkAttachment {
  return workloadNetworkAttachmentSchema.parse({ name, ...over })
}
