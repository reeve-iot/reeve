import { QueryObserver, type QueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { usableTimeZone } from '../../home/startGreeting'
import type { HomeView, RoomView, SceneView } from '../contract/refs'
import { keepById, keptSnapshot, mayAny, observe, type Reading } from './reading'

export function openRoomsReading(client: QueryClient, changed: () => void): Reading<RoomView[]> {
  let value: RoomView[] = []
  const rooms = observe(
    () =>
      new QueryObserver(client, {
        queryKey: queryKeys.rooms,
        queryFn: ({ signal }) => apiClient.rooms.list(signal),
      }),
    changed,
  )
  return {
    snapshot: () =>
      keptSnapshot(rooms.result(), (data) => {
        value = keepById(value, data.map((room) => ({ id: room.id, name: room.name })))
        return value
      }),
    observes: rooms.observes,
    reopen: rooms.reopen,
    close: rooms.close,
  }
}

function observeScenes(client: QueryClient, changed: () => void) {
  return observe(
    () =>
      new QueryObserver(client, {
        queryKey: queryKeys.scenes,
        queryFn: ({ signal }) => apiClient.scenes.list(signal),
      }),
    changed,
  )
}

export function openScenesReading(client: QueryClient, changed: () => void): Reading<SceneView[]> {
  let scenes: ReturnType<typeof observeScenes> | null = null
  let value: SceneView[] = []

  const followPermission = () => {
    const allowed = mayAny('scenes.control', 'scenes.manage')
    if (allowed) scenes ??= observeScenes(client, changed)
    else {
      scenes?.close()
      scenes = null
    }
  }
  followPermission()

  return {
    snapshot: () => {
      if (!scenes) return { status: 'missing' }
      return keptSnapshot(scenes.result(), (data) => {
        value = keepById(
          value,
          data.map(({ id, name, icon, color, isEnabled, deviceIds }) => ({ id, name, icon, color, isEnabled, deviceIds })),
        )
        return value
      })
    },
    observes: (query) => scenes?.observes(query) ?? false,
    reopen: () => scenes?.reopen(),
    permissionsChanged: followPermission,
    close: () => scenes?.close(),
  }
}

export function openHomeReading(client: QueryClient, changed: () => void): Reading<HomeView> {
  let value: HomeView | undefined
  const home = observe(
    () =>
      new QueryObserver(client, {
        queryKey: queryKeys.home,
        queryFn: ({ signal }) => apiClient.home.get(signal),
        retry: false,
      }),
    changed,
  )
  return {
    snapshot: () =>
      keptSnapshot(home.result(), (data) => {
        const timeZone = usableTimeZone(data.timeZoneId) ?? null
        const currency = data.currency?.trim() || null
        if (value?.timeZone !== timeZone || value.currency !== currency) value = { timeZone, currency }
        return value
      }),
    observes: home.observes,
    reopen: home.reopen,
    close: home.close,
  }
}
