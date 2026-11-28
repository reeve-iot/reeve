import type { Alert } from '../../contracts/alertContracts'

export function rollIntentId(alert: Pick<Alert, 'metadataJson'>): string | null {
  if (!alert.metadataJson) return null
  try {
    const value: unknown = JSON.parse(alert.metadataJson)
    const id = typeof value === 'object' && value !== null ? (value as Record<string, unknown>).intentId : null
    return typeof id === 'string' && id !== '' ? id : null
  } catch {
    return null
  }
}
