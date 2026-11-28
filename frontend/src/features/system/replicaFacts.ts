import type { RecoveryStatusResponse, SystemStatusReplica } from '../../contracts/generated/ops'
import type { SystemStatusResponse } from '../../contracts/systemStatusContracts'
import { formatTimestamp } from '../../lib/formatDate'

export interface ReplicaFailure {
  headline: string
  reason: string | null
}

export function replicaFailure(replica: SystemStatusReplica, threshold = 0): ReplicaFailure | null {
  if (replica.refusalReason) return null
  const current = replica.consecutiveFailures > 0 || replica.safeMode === true || replica.bootState === 'Failed'
  if (!current || (!replica.lastFailureUtc && !replica.lastFailureReason)) return null
  const when = replica.lastFailureUtc ? ` ${formatTimestamp(replica.lastFailureUtc, { variant: 'absolute' })}` : ''
  const count = replica.consecutiveFailures
  const ofThreshold = threshold >= count
  const headline = count > 0
    ? `${ofThreshold && threshold > 0 ? `${count} of ${threshold}` : count} failed ${count === 1 && !ofThreshold ? 'boot' : 'boots'}, last failure${when}`
    : `Last boot failure${when}`
  return { headline, reason: replica.lastFailureReason }
}

export function replicaRefusal(replica: SystemStatusReplica): string | null {
  if (!replica.refusalReason) return null
  const when = replica.lastFailureUtc ? ` ${formatTimestamp(replica.lastFailureUtc, { variant: 'absolute' })}` : ''
  return `Refused to start${when}: ${replica.refusalReason}`
}

export function safeModeReplicaIds(status: RecoveryStatusResponse | undefined): string[] {
  if (!status) return []
  const flagged = status.replicas.filter((replica) => replica.atAutoEngageThreshold)
  const ids = flagged.map((replica) => replica.replicaId)
  return status.safeMode && !flagged.some((replica) => replica.isCurrent) ? [...ids, status.replicaId] : ids
}

export function inSafeMode(status: RecoveryStatusResponse | undefined): boolean {
  return !!status && (status.safeMode || safeModeReplicaIds(status).length > 0)
}

export function noStatusReport(replica: SystemStatusReplica): string | null {
  if (replica.reportedAtUtc !== null || replica.expectedToReport === false) return null
  return replica.lastSeenLiveUtc && replica.bootState !== 'Running' ? `no status report since ${formatTimestamp(replica.lastSeenLiveUtc, { variant: 'absolute' })}` : 'no status report'
}

export function expectedReplicaCount(status: SystemStatusResponse): number | null {
  const detail = status.boxes.find((box) => box.id === 'cluster')?.detail
  if (!detail || !('replicas' in detail)) return null
  return detail.replicas.filter((replica) => replica.expectedToReport !== false).length
}
