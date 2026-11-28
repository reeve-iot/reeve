import { getFreshnessTone, getSourceHealthTone, type StatusTone } from '../../ui/statusTone'

export interface DeviceStatus {
  tone: StatusTone
  label: string
  since: string | null
}

export function deviceStatus(health: string | null, freshness: string | null): DeviceStatus {
  const healthTone = health === null ? null : getSourceHealthTone(health)
  if (healthTone === 'danger') return { tone: 'danger', label: 'Offline', since: 'last seen' }
  if (freshness !== null && freshness.trim().toLowerCase() !== 'unknown' && getFreshnessTone(freshness) !== 'success') return { tone: 'warning', label: 'Not reporting', since: 'last data' }
  if (healthTone === 'warning') return { tone: 'warning', label: 'Degraded', since: 'last seen' }
  if (healthTone === 'success') return { tone: 'success', label: 'Online', since: null }
  return { tone: 'neutral', label: health ?? 'Unknown', since: 'last seen' }
}
