export type StatusTone = 'neutral' | 'success' | 'warning' | 'danger' | 'info'

export function getFreshnessTone(freshness: string): StatusTone {
  const normalized = freshness.trim().toLowerCase()

  if (normalized === 'fresh') {
    return 'success'
  }

  if (normalized === 'stale') {
    return 'warning'
  }

  return 'danger'
}

export function getWorkflowExecutionStatusTone(status: string): StatusTone {
  switch (status) {
    case 'Succeeded':
      return 'success'
    case 'Failed':
      return 'danger'
    case 'Cancelled':
      return 'neutral'
    case 'TimedOut':
      return 'warning'
    default:
      return 'info'
  }
}

export function formatWorkflowExecutionStatus(status: string): string {
  switch (status) {
    case 'TimedOut':
      return 'Timed out'
    default:
      return status
  }
}

export function toneToChipColor(tone: StatusTone): 'success' | 'warning' | 'error' | 'info' | 'default' {
  switch (tone) {
    case 'success': return 'success'
    case 'warning': return 'warning'
    case 'danger': return 'error'
    case 'info': return 'info'
    default: return 'default'
  }
}

export function getSourceHealthTone(health: string): StatusTone {
  switch (health.trim().toLowerCase()) {
    case 'online':
      return 'success'
    case 'degraded':
      return 'warning'
    case 'offline':
      return 'danger'
    default:
      return 'neutral'
  }
}

export function getHealthTone(status: string): StatusTone {
  const normalized = status.trim().toLowerCase()

  if (normalized === 'configurednotchecked') {
    return 'neutral'
  }

  if (normalized === 'healthy' || normalized === 'ready' || normalized === 'accepted') {
    return 'success'
  }

  if (normalized === 'degraded' || normalized === 'planned' || normalized === 'stale') {
    return 'warning'
  }

  if (
    normalized === 'unhealthy' ||
    normalized === 'failed' ||
    normalized === 'error' ||
    normalized === 'faulted'
  ) {
    return 'danger'
  }

  return 'info'
}
