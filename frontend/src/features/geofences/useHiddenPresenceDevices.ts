import { useCallback, useMemo, useState } from 'react'

export const HIDDEN_PRESENCE_DEVICES_KEY = 'reeve.map.hiddenPresenceDevices'

export function hiddenPresenceDevicesKey(userId: string | null | undefined): string {
  return userId ? `${HIDDEN_PRESENCE_DEVICES_KEY}.${userId}` : HIDDEN_PRESENCE_DEVICES_KEY
}

function read(storageKey: string): Set<string> {
  try {
    const raw = window.localStorage.getItem(storageKey)
    if (!raw) return new Set()
    const parsed: unknown = JSON.parse(raw)
    return Array.isArray(parsed)
      ? new Set(parsed.filter((id): id is string => typeof id === 'string'))
      : new Set()
  } catch {
    return new Set()
  }
}

export function clearHiddenPresenceDevices(): void {
  try {
    const doomed: string[] = []
    for (let index = 0; index < window.localStorage.length; index += 1) {
      const key = window.localStorage.key(index)
      if (key === HIDDEN_PRESENCE_DEVICES_KEY || key?.startsWith(`${HIDDEN_PRESENCE_DEVICES_KEY}.`)) {
        doomed.push(key)
      }
    }
    doomed.forEach((key) => window.localStorage.removeItem(key))
  } catch {
  }
}

export function useHiddenPresenceDevices(userId: string | null | undefined) {
  const storageKey = hiddenPresenceDevicesKey(userId)
  const initial = useMemo(() => read(storageKey), [storageKey])
  const [byKey, setByKey] = useState<Record<string, Set<string>>>({})
  const hidden = byKey[storageKey] ?? initial

  const toggle = useCallback((deviceId: string) => {
    setByKey((current) => {
      const next = new Set(current[storageKey] ?? read(storageKey))
      if (next.has(deviceId)) next.delete(deviceId)
      else next.add(deviceId)
      try {
        window.localStorage.setItem(storageKey, JSON.stringify([...next]))
      } catch {
      }
      return { ...current, [storageKey]: next }
    })
  }, [storageKey])

  const isVisible = useCallback((deviceId: string) => !hidden.has(deviceId), [hidden])

  return { hidden, isVisible, toggle }
}
