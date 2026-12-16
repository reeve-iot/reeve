import { useSingletonApplication } from '../../applications/applicationQueries'

export { manifestJsonOf, useApplicationsRealtimeSync } from '../../applications/applicationQueries'

export const MATTER_BRIDGE_APPLICATION_TYPE = 'matter-bridge'
export const MATTER_BRIDGE_WORKLOAD_ID = 'matter-bridge'

export function useMatterBridgeApplication(enabled = true) {
  return useSingletonApplication(MATTER_BRIDGE_APPLICATION_TYPE, enabled)
}
