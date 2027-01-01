import { useQuery } from '@tanstack/react-query'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { useHasAnyPermission } from '../../auth/authStore'
import type { Helper } from '../../../contracts/helperContracts'

export function useCanChangeHelper(helper: Helper | undefined) {
  const managesHelpers = useHasAnyPermission('helpers.manage')
  const controlsDevices = useHasAnyPermission('devices.control')
  const attachedDeviceId = helper?.attachedToLogicalDeviceId ?? null
  const needsDeviceAccess = !managesHelpers && controlsDevices && attachedDeviceId !== null

  const { data: device } = useQuery({
    ...typedDeviceQueryOptions(attachedDeviceId ?? ''),
    enabled: needsDeviceAccess,
  })

  if (managesHelpers) return true
  if (!controlsDevices) return false
  return attachedDeviceId === null || device?.effectiveAccess.canControl === true
}
