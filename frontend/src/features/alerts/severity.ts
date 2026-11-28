import type { AlertSeverity } from '../../contracts/alertContracts'

export type SeverityTone = 'info' | 'warning' | 'error'

export const SEVERITY_TONE: Record<AlertSeverity, SeverityTone> = {
  Info: 'info', Warning: 'warning', Error: 'error', Critical: 'error',
}

const RANK: Record<AlertSeverity, number> = { Info: 0, Warning: 1, Error: 2, Critical: 3 }

export function worstSeverity(severities: readonly AlertSeverity[]): AlertSeverity | null {
  let worst: AlertSeverity | null = null
  for (const severity of severities) {
    if (worst === null || RANK[severity] > RANK[worst]) worst = severity
  }
  return worst
}
