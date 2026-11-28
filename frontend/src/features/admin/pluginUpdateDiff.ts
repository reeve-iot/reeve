import type { RequestedPermission } from '../../contracts/generated/plugins'
import type { WorkloadUpdateDiffResponse } from '../../contracts/generated/workloads'
import type { WorkloadWizardStepId } from '../workloads/wizard/wizardTypes'
import { WORKLOAD_WIZARD_STEPS } from '../workloads/wizard/wizardTypes'
import { adoptableWorkloads } from './resourceAdoption'
import { everyReviewedWorkload } from '../workloads/update/reviewedInstances'

export interface UpdateAsksDelta {
  permissions: RequestedPermission[]
  deviceTypes: string[]
  hosts: string[]
}

export function hasAnyAsks(asks: UpdateAsksDelta): boolean {
  return (
    asks.permissions.length > 0
    || asks.deviceTypes.length > 0
    || asks.hosts.length > 0
  )
}

function isPreviewClean(preview: WorkloadUpdateDiffResponse | null | undefined): boolean {
  if (!preview || !preview.ok) return false
  if (preview.requiresApprove) return false
  if (preview.addedWorkloadIds.length > 0) return false
  if (preview.anyNewRequiredParameters) return false
  if (everyReviewedWorkload(preview).some((w) => w.escalations.length > 0)) return false
  return true
}

export function isCleanUpdateDiff(
  preview: WorkloadUpdateDiffResponse | null | undefined,
  asks: UpdateAsksDelta,
): boolean {
  return isPreviewClean(preview) && !hasAnyAsks(asks)
}

export function unavailablePreview(input: {
  error: string
  pluginInstanceId?: string
  fromVersion?: string | null
  toVersion?: string | null
}): WorkloadUpdateDiffResponse {
  return {
    ok: false,
    error: input.error,
    pluginInstanceId: input.pluginInstanceId ?? '',
    fromVersion: input.fromVersion ?? null,
    toVersion: input.toVersion ?? null,
    workloads: [],
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: false,
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyApiSchemaChanged: false,
    anyApiSchemaUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    requiresApprove: false,
    informationalNotes: [],
    instances: [],
  }
}

export interface UpdateWizardStepsInput {
  isUpdate: boolean
  preview: WorkloadUpdateDiffResponse | null | undefined
  hasAsks: boolean
}

export function updateWizardSteps({ isUpdate, preview, hasAsks }: UpdateWizardStepsInput): WorkloadWizardStepId[] {
  if (!isUpdate) {
    return [...WORKLOAD_WIZARD_STEPS]
  }

  const clean = isPreviewClean(preview) && !hasAsks
  const anyNewRequiredParameters = preview?.anyNewRequiredParameters ?? false
  const workloadAdded = (preview?.addedWorkloadIds.length ?? 0) > 0

  const steps: WorkloadWizardStepId[] = []
  if (!clean) steps.push('consent')
  if (anyNewRequiredParameters) steps.push('parameters')
  if (anyNewRequiredParameters || workloadAdded) steps.push('prerequisites')
  if (adoptableWorkloads(preview?.workloads ?? []).length > 0) steps.push('resources')
  steps.push('deploy')
  return steps
}
