import { useEffect, useRef } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import type { CanonicalCapabilityStateValue } from '../../contracts/capabilityAvailability'
import { queryKeys } from '../../lib/queryKeys'

export const HISTORY_REFRESH_WINDOW_MS = 1500

export function useHistoryFollowsDeviceState(
  deviceId: string | null | undefined,
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> | null | undefined,
) {
  const queryClient = useQueryClient()
  const stamp = canonicalState ? JSON.stringify(canonicalState, (_key, value: unknown) => value ?? undefined) : null
  const previous = useRef<{ deviceId: string | null | undefined; stamp: string | null } | null>(null)
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null)

  useEffect(() => {
    const last = previous.current
    previous.current = { deviceId, stamp }
    if (!deviceId || stamp === null || last?.deviceId !== deviceId || last.stamp === null) return
    if (last.stamp === stamp || timer.current !== null) return
    timer.current = setTimeout(() => {
      timer.current = null
      void queryClient.invalidateQueries({ queryKey: queryKeys.deviceHistory(deviceId), exact: true })
    }, HISTORY_REFRESH_WINDOW_MS)
  }, [deviceId, stamp, queryClient])

  useEffect(
    () => () => {
      if (timer.current !== null) clearTimeout(timer.current)
      timer.current = null
    },
    [deviceId],
  )
}
