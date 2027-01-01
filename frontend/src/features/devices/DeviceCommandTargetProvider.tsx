import { useMemo, type ReactNode } from 'react'
import { DeviceCommandTargetContext, resolveDeviceCommandTarget, type DeviceCommandTarget } from './commandTarget'
import type { CriticalScope } from './critical/criticalCommand'

export function DeviceCommandTargetProvider({
  layer,
  logicalDeviceId = null,
  critical,
  commandTarget,
  children,
}: {
  layer: 'logical' | 'physical'
  logicalDeviceId?: string | null
  critical: CriticalScope | null
  commandTarget?: DeviceCommandTarget
  children: ReactNode
}) {
  const target = useMemo(
    () => commandTarget ?? resolveDeviceCommandTarget(layer, logicalDeviceId, critical),
    [commandTarget, layer, logicalDeviceId, critical],
  )
  return <DeviceCommandTargetContext.Provider value={target}>{children}</DeviceCommandTargetContext.Provider>
}
