import type { StatusTone } from '../../ui/statusTone'

export function toneToChipColor(tone: StatusTone): 'success' | 'warning' | 'error' | 'info' | 'default' {
  switch (tone) {
    case 'success': return 'success'
    case 'warning': return 'warning'
    case 'danger': return 'error'
    case 'info': return 'info'
    default: return 'default'
  }
}

export function preflightTone(status: string): StatusTone {
  switch (status.trim().toLowerCase()) {
    case 'pass': return 'success'
    case 'fail': return 'danger'
    case 'manual': return 'warning'
    default: return 'neutral'
  }
}

export function formatHexId(value: number): string {
  return `0x${value.toString(16).toUpperCase().padStart(4, '0')}`
}

export function formatDeviceType(deviceType: string): string {
  return deviceType.replace(/([a-z0-9])([A-Z])/g, '$1 $2')
}
