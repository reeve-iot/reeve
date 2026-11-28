import type { StatusTone } from '../../ui/statusTone'
import type { WorkloadInstanceSummary } from '../../../contracts/generated/workloads'

const STATE_SEVERITY: readonly string[] = [
  'Failed',
  'VersionSkew',
  'Unknown',
  'Degraded',
  'Deploying',
  'Terminating',
  'Switching',
  'AdoptionPending',
  'PendingConfiguration',
  'ExternallyManaged',
  'Healthy',
]

export function stateSeverityIndex(state: string): number {
  const idx = STATE_SEVERITY.indexOf(state)
  if (idx !== -1) return idx
  if (state === 'Suspended') return STATE_SEVERITY.length
  return STATE_SEVERITY.indexOf('Unknown')
}

export function stateTone(state: string): StatusTone {
  if (state === 'Healthy') return 'success'
  if (state === 'Suspended') return 'neutral'
  if (state === 'Failed' || state === 'VersionSkew' || state === 'Unknown') return 'danger'
  if (state === 'Degraded' || state === 'PendingConfiguration') return 'warning'
  return 'info'
}

export function sortInstancesWorstFirst(
  instances: readonly WorkloadInstanceSummary[],
): WorkloadInstanceSummary[] {
  return [...instances].sort((a, b) => {
    const bySeverity = stateSeverityIndex(a.state) - stateSeverityIndex(b.state)
    if (bySeverity !== 0) return bySeverity
    return a.workloadId.localeCompare(b.workloadId)
  })
}
