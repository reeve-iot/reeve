import type { ViewMode } from '../viewMode/viewMode'

export function deriveDashboardReadOnly(mode: ViewMode): boolean {
  return mode === 'basic'
}
