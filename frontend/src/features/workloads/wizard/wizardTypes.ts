import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import type { InstallPluginFromRepositoryRequest } from '../../../contracts/generated/plugins'

export type WorkloadProviderName = WorkloadProvider

export interface WorkloadWizardTarget {
  repositoryId: string
  version: string
  seedKey: string | null
  moduleId: string
  manifestJson: string | null
}

export interface WorkloadWizardState {
  deploymentConsentAcknowledged: boolean
  provider: WorkloadProviderName | null
  parameters: Record<string, string | null>
  retainedRestore: Record<string, { volumeId: string; resourceName: string } | 'fresh'>
}

export interface WizardStepValidity {
  canAdvance: boolean
  blockingReason?: string
}

export interface WorkloadWizardStepProps {
  target: WorkloadWizardTarget
  state: WorkloadWizardState
  patch: (partial: Partial<WorkloadWizardState>) => void
  onValidityChange: (validity: WizardStepValidity) => void
  userPermissions: string[]
}

export const WORKLOAD_WIZARD_STEPS = [
  'consent',
  'provider',
  'parameters',
  'prerequisites',
  'deploy',
] as const
export type WorkloadWizardStepId = (typeof WORKLOAD_WIZARD_STEPS)[number] | 'resources'

export const WORKLOADS_APPROVE = 'workloads.approve'

export const NETWORK_CONSENT_PARAMETER_KEYS = ['network.mode', 'network.attachments'] as const

export type NetworkConsentChoice = Record<(typeof NETWORK_CONSENT_PARAMETER_KEYS)[number], string | null>

export function readNetworkConsentChoice(parameters: Record<string, string | null>): NetworkConsentChoice {
  return {
    'network.mode': parameters['network.mode'] ?? null,
    'network.attachments': parameters['network.attachments'] ?? null,
  }
}

export function networkChoiceInvalidatesConsent(previous: NetworkConsentChoice, next: NetworkConsentChoice): boolean {
  return NETWORK_CONSENT_PARAMETER_KEYS.some((key) => previous[key] !== null && previous[key] !== next[key])
}

export function sameNetworkChoice(a: NetworkConsentChoice, b: NetworkConsentChoice): boolean {
  return NETWORK_CONSENT_PARAMETER_KEYS.every((key) => a[key] === b[key])
}

export interface WorkloadInstallRequestInputs {
  version: string
  identity: { displayName: string; isEnabled: boolean; includeConfig: boolean }
  config: Record<string, string>
  grantedPermissions: string[]
  grantedDeviceTypes: string[]
  grantedHosts: string[]
  consentInherited: boolean
  state: WorkloadWizardState
  acknowledgedAnomalies?: string[]
  adoptDeclaredResourceWorkloadIds?: string[]
}

export function buildWorkloadInstallRequest(
  inputs: WorkloadInstallRequestInputs,
): InstallPluginFromRepositoryRequest {
  const { identity, state } = inputs

  const deploymentParameters: Record<string, string | null> = { ...state.parameters }
  for (const choice of Object.values(state.retainedRestore)) {
    if (choice !== 'fresh' && choice && typeof choice === 'object') {
      deploymentParameters[`existingClaim.${choice.volumeId}`] = choice.resourceName
    }
  }
  const hasDeploymentParameters = Object.keys(deploymentParameters).length > 0

  return {
    version: inputs.version,
    displayName: identity.displayName,
    isEnabled: identity.isEnabled,
    grantedPermissions: inputs.grantedPermissions,
    grantedDeviceTypes: inputs.grantedDeviceTypes,
    grantedHosts: inputs.grantedHosts,
    ...(identity.includeConfig ? { config: inputs.config } : {}),
    workloadConsentAcknowledged: inputs.consentInherited ? true : state.deploymentConsentAcknowledged,
    ...(hasDeploymentParameters ? { deploymentParameters } : {}),
    ...(inputs.acknowledgedAnomalies !== undefined
      ? { acknowledgedAnomalies: inputs.acknowledgedAnomalies }
      : {}),
    ...(inputs.adoptDeclaredResourceWorkloadIds?.length
      ? { adoptDeclaredResourceWorkloadIds: inputs.adoptDeclaredResourceWorkloadIds }
      : {}),
  }
}
