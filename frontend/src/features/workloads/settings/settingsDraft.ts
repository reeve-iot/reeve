import { ApiError } from '../../../lib/http'
import { workloadSettingsRefusalCodeSchema } from '../../../contracts/workloadContracts'
import type {
  KubernetesConnectionMode,
  WorkloadOrchestratorSettingsWritable,
  WorkloadProviderEntry,
} from '../../../contracts/workloadContracts'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import {
  workloadSettingsRefusalResponseSchema,
  type WorkloadOrchestratorConfig,
  type WorkloadSettingsRefusalResponse,
} from '../../../contracts/generated/workloads'


export const SECRET_MASK = '••••••••'

export function extractSettingsRefusal(error: unknown): WorkloadSettingsRefusalResponse | null {
  if (!(error instanceof ApiError) || error.status !== 409 || error.data == null) {
    return null
  }
  const parsed = workloadSettingsRefusalResponseSchema.safeParse(error.data)
  return parsed.success && workloadSettingsRefusalCodeSchema.safeParse(parsed.data.code).success ? parsed.data : null
}

export function extractSettingsValidationError(error: unknown): string | null {
  if (error instanceof ApiError && error.status === 400) {
    return error.message
  }
  return null
}

function orUndefined(value: string | null | undefined): string | undefined {
  const trimmed = (value ?? '').trim()
  return trimmed.length > 0 ? trimmed : undefined
}

export interface RegistryCredentialDraft {
  hostPattern: string
  username: string
  token: string
  tokenMasked: boolean
  serverMask?: string
  authType?: string
}

export interface MirrorDraft {
  matchRegistry: string
  mirrorRegistry: string
}

export interface SettingsDraft {
  provider: WorkloadProvider | null
  allowUnpinnedImages: boolean
  kubernetes: {
    namespace: string
    connectionMode: KubernetesConnectionMode
    kubeconfig: string
    kubeconfigMasked: boolean
    kubeconfigServerMask?: string
    kubeconfigContext: string
    defaultStorageClassName: string
    imagePullSecretName: string
    allowUnsupportedOverrides: boolean
    gatewayUrl: string
  }
  docker: {
    socketUri: string
    networkName: string
    volumeNamePrefix: string
    gatewayUrl: string
    registryCredentials: RegistryCredentialDraft[]
  }
  manual: {
    externalGatewayUrl: string
  }
  mirrors: MirrorDraft[]
}

export function draftFromSettings(settings: WorkloadOrchestratorSettingsWritable): SettingsDraft {
  const k = settings.providers?.kubernetes ?? {}
  const d = settings.providers?.docker ?? {}
  const m = settings.providers?.manual ?? {}
  return {
    provider: settings.provider ?? null,
    allowUnpinnedImages: settings.allowUnpinnedImages ?? false,
    kubernetes: {
      namespace: k.namespace ?? '',
      connectionMode: k.connectionMode ?? 'inCluster',
      kubeconfig: k.kubeconfig && k.kubeconfig.trim().length > 0 ? SECRET_MASK : '',
      kubeconfigMasked: !!(k.kubeconfig && k.kubeconfig.trim().length > 0),
      kubeconfigServerMask: k.kubeconfig && k.kubeconfig.trim().length > 0 ? k.kubeconfig : undefined,
      kubeconfigContext: k.kubeconfigContext ?? '',
      defaultStorageClassName: k.defaultStorageClassName ?? '',
      imagePullSecretName: k.imagePullSecretName ?? '',
      allowUnsupportedOverrides: k.allowUnsupportedOverrides ?? false,
      gatewayUrl: k.gatewayUrl ?? '',
    },
    docker: {
      socketUri: d.socketUri ?? '',
      networkName: d.networkName ?? '',
      volumeNamePrefix: d.volumeNamePrefix ?? '',
      gatewayUrl: d.gatewayUrl ?? '',
      registryCredentials: (d.registryCredentials ?? []).map((c): RegistryCredentialDraft => {
        const hasStoredToken = typeof c.token === 'string' && c.token.trim().length > 0
        return {
          hostPattern: c.hostPattern,
          username: c.username,
          token: hasStoredToken ? SECRET_MASK : '',
          tokenMasked: hasStoredToken,
          serverMask: hasStoredToken ? c.token : undefined,
          authType: c.authType,
        }
      }),
    },
    manual: { externalGatewayUrl: m.externalGatewayUrl ?? '' },
    mirrors: (settings.mirrors ?? []).map((mi) => ({
      matchRegistry: mi.matchRegistry,
      mirrorRegistry: mi.mirrorRegistry,
    })),
  }
}

function isBlankCredentialRow(c: RegistryCredentialDraft): boolean {
  return (
    c.hostPattern.trim().length === 0 &&
    c.username.trim().length === 0 &&
    !c.tokenMasked &&
    c.token.trim().length === 0
  )
}

function hasBlankedToken(c: RegistryCredentialDraft): boolean {
  return !c.tokenMasked && c.token.trim().length === 0
}

export function validateRegistryCredentials(draft: SettingsDraft): Map<number, string> {
  const errors = new Map<number, string>()
  draft.docker.registryCredentials.forEach((c, index) => {
    if (isBlankCredentialRow(c)) {
      return
    }
    if (hasBlankedToken(c)) {
      errors.set(index, 'Enter a token or remove this credential — the stored secret is empty and cannot be saved.')
    }
  })
  return errors
}

export function registryCredentialsAreValid(draft: SettingsDraft): boolean {
  return validateRegistryCredentials(draft).size === 0
}

export function buildSelection(draft: SettingsDraft): WorkloadOrchestratorConfig {
  return {
    provider: draft.provider,
    allowUnpinnedImages: draft.allowUnpinnedImages,
    mirrors: draft.mirrors
      .filter((m) => m.matchRegistry.trim().length > 0 || m.mirrorRegistry.trim().length > 0)
      .map((m) => ({ matchRegistry: m.matchRegistry.trim(), mirrorRegistry: m.mirrorRegistry.trim() })),
  }
}

export function buildKubernetesEntry(draft: SettingsDraft): WorkloadProviderEntry {
  const k = draft.kubernetes
  const remote = k.connectionMode === 'remoteKubeconfig'
  return {
    namespace: orUndefined(k.namespace) ?? null,
    connectionMode: k.connectionMode,
    kubeconfig: remote
      ? k.kubeconfigMasked
        ? (k.kubeconfigServerMask ?? SECRET_MASK)
        : (orUndefined(k.kubeconfig) ?? null)
      : null,
    kubeconfigContext: remote ? (orUndefined(k.kubeconfigContext) ?? null) : null,
    defaultStorageClassName: orUndefined(k.defaultStorageClassName) ?? null,
    imagePullSecretName: orUndefined(k.imagePullSecretName) ?? null,
    allowUnsupportedOverrides: k.allowUnsupportedOverrides,
    gatewayUrl: orUndefined(k.gatewayUrl) ?? null,
  }
}

export function buildDockerEntry(draft: SettingsDraft): WorkloadProviderEntry {
  const d = draft.docker
  return {
    socketUri: orUndefined(d.socketUri) ?? null,
    networkName: orUndefined(d.networkName) ?? null,
    volumeNamePrefix: orUndefined(d.volumeNamePrefix) ?? null,
    gatewayUrl: orUndefined(d.gatewayUrl) ?? null,
    registryCredentials: d.registryCredentials
      .filter((c) => !isBlankCredentialRow(c) && !hasBlankedToken(c))
      .map((c) => ({
        hostPattern: c.hostPattern.trim(),
        username: c.username.trim(),
        token: c.tokenMasked ? (c.serverMask ?? SECRET_MASK) : c.token,
        authType: c.authType,
      })),
  }
}

export function buildManualEntry(draft: SettingsDraft): WorkloadProviderEntry {
  return { externalGatewayUrl: orUndefined(draft.manual.externalGatewayUrl) ?? null }
}

export function buildProviderEntry(provider: WorkloadProvider, draft: SettingsDraft): WorkloadProviderEntry | null {
  switch (provider) {
    case 'kubernetes':
      return buildKubernetesEntry(draft)
    case 'docker':
      return buildDockerEntry(draft)
    case 'manual':
      return buildManualEntry(draft)
    default:
      return null
  }
}

export function settingsFromResponse(response: {
  workloadOrchestrator: WorkloadOrchestratorConfig
  workloadProviders: { providers: NonNullable<WorkloadOrchestratorSettingsWritable['providers']> }
}): WorkloadOrchestratorSettingsWritable {
  return { ...response.workloadOrchestrator, providers: response.workloadProviders.providers }
}
