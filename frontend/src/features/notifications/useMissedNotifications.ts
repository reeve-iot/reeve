import { useCallback, useEffect, useState } from 'react'
import type { UserNotificationResponse } from '../../contracts/generated/automations'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import type { AutomationNotification } from '../devices/useDeviceRealtimeSync'
import { moveNotificationCursor, readNotificationCursor, rememberSeenNotification } from './notificationCursor'

export function useMissedNotifications() {
  const userId = useAuthStore((state) => state.user?.id)
  const [missed, setMissed] = useState<UserNotificationResponse[]>([])

  useEffect(() => {
    if (userId === undefined) return
    let request = new AbortController()

    const fetchMissed = async (signal: AbortSignal) => {
      const response = await apiClient.notifications.list(readNotificationCursor(userId).latestId, signal)
      if (signal.aborted) return
      const { seenIds } = readNotificationCursor(userId)
      moveNotificationCursor(userId, response.latestId)
      const unseen = response.items.filter((item) => !seenIds.includes(item.id))
      if (unseen.length > 0) setMissed((current) => [...current, ...unseen])
    }

    const refresh = () => {
      request.abort()
      request = new AbortController()
      void fetchMissed(request.signal).catch(() => undefined)
    }

    const rememberLive = (event: Event) => {
      const { id } = (event as CustomEvent<AutomationNotification>).detail
      if (typeof id === 'number') rememberSeenNotification(userId, id)
    }

    window.addEventListener('reeve:notification', rememberLive)
    window.addEventListener('reeve:realtime-reconnected', refresh)
    refresh()
    return () => {
      window.removeEventListener('reeve:notification', rememberLive)
      window.removeEventListener('reeve:realtime-reconnected', refresh)
      request.abort()
    }
  }, [userId])

  const dismiss = useCallback(() => setMissed([]), [])

  return { missed, dismiss }
}
