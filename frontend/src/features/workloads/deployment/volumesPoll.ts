import type { WorkloadVolumeResizeState, WorkloadVolumeStatus } from '../../../contracts/generated/workloads'

const RESIZE_POLL_MS = 2500
const MISSING_CLAIM_POLL_MS = 15000

export function isResizeInFlight(state: WorkloadVolumeResizeState): boolean {
  return state === 'resizing' || state === 'fileSystemResizePending'
}

export function volumesPollInterval(volumes: readonly WorkloadVolumeStatus[], reconciles: boolean): number | false {
  if (volumes.some((v) => isResizeInFlight(v.resizeState) || v.resizeState === 'resizeRequested')) return RESIZE_POLL_MS
  return reconciles && volumes.some((v) => v.resizeState === 'missing') ? MISSING_CLAIM_POLL_MS : false
}
