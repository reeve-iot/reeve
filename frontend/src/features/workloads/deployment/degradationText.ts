import type { WorkloadFeatureWeight } from '../../../contracts/generated/workloads'

export const adjustedAutomaticallyNote = 'Reeve adjusted this automatically; you do not need to do anything.'

export const degradationCheckIdPrefix = 'feature-degraded:'

export function isCalmDegradationWeight(weight: WorkloadFeatureWeight): boolean {
  return weight === 'none' || weight === 'performance'
}

export function isDegradationCheckId(id: string): boolean {
  return id.startsWith(degradationCheckIdPrefix)
}
