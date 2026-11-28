import type { AlertBox } from '../../contracts/alertContracts'
import { useAlerts } from '../alerts/useAlerts'

export function useBoxAlerts(boxId: string, enabled = true) {
  return useAlerts({ boxId, state: 'Open', needsAttention: true, limit: 50 }, { enabled })
}

export function useAreaAlerts(area: AlertBox, enabled = true) {
  return useAlerts({ box: area, state: 'Open', needsAttention: true, limit: 50 }, { enabled })
}
