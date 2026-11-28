import type {
  WorkloadUpdateDiffResponse,
  WorkloadUpdateWorkloadDiff,
} from '../../../contracts/generated/workloads'

export interface ReviewedInstance {
  instanceId: string
  workloads: WorkloadUpdateWorkloadDiff[]
  error: string | null
}

export function reviewedInstances(diff: Pick<WorkloadUpdateDiffResponse, 'pluginInstanceId' | 'workloads' | 'instances'>): ReviewedInstance[] {
  if (diff.instances.length <= 1) {
    return [{ instanceId: diff.pluginInstanceId, workloads: diff.workloads, error: null }]
  }
  return diff.instances.map((instance) => ({
    instanceId: instance.moduleInstanceId,
    workloads: instance.workloads,
    error: instance.ok ? null : (instance.error ?? 'This instance could not be reviewed.'),
  }))
}

export function everyReviewedWorkload(diff: Pick<WorkloadUpdateDiffResponse, 'pluginInstanceId' | 'workloads' | 'instances'>): WorkloadUpdateWorkloadDiff[] {
  return reviewedInstances(diff).flatMap((instance) => instance.workloads)
}
