import { useMemo, type ReactNode } from 'react'
import { DeviceCommandTargetContext, resolveDeviceCommandTarget } from './commandTarget'
import type { CriticalScope } from './critical/criticalCommand'

export function DeviceCommandTargetProvider({
  layer,
  logicalDeviceId = null,
  critical,
  children,
}: {
  layer: 'logical' | 'physical'
  logicalDeviceId?: string | null
  critical: CriticalScope | null
  children: ReactNode
}) {
  const target = useMemo(
    () => resolveDeviceCommandTarget(layer, logicalDeviceId, critical),
    [layer, logicalDeviceId, critical],
  )
  return <DeviceCommandTargetContext.Provider value={target}>{children}</DeviceCommandTargetContext.Provider>
}
