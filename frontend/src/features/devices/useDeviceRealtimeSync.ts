import { useEffect } from 'react'
import type { QueryKey } from '@tanstack/react-query'
import { HubConnectionState, LogLevel } from '@microsoft/signalr'
import type {
  DeviceDefinitionChangedEvent,
  DeviceSourceStateChangedEvent,
  DeviceStateChangedEvent,
} from '../../contracts/deviceContracts'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import type {
  DeviceAvailabilityChangedEvent,
  DeviceCommandLogResponse,
  DeviceCommandStatusChangedEvent,
  DeviceEventOccurredEvent,
  LogicalDevice,
  LogicalDeviceChangedEvent,
  LogicalDeviceActiveSourceChangedEvent,
  LogicalDeviceRemovedEvent,
  PhysicalDeviceRemovedEvent,
} from '../../contracts/generated/devices'
import type { PhysicalDeviceDetailResponse, PhysicalDeviceSummaryResponse } from '../../contracts/physicalDevices'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import {
  createRestartLoop,
  hubConnectionBuilder,
  IMMEDIATE_RECONNECT,
} from '../../lib/hubConnection'
import { relayDeviceHubConnected, relayDeviceModelFindingsChanged } from '../../lib/deviceFindingsEvents'
import { useAuthStore } from '../auth/authStore'
import { noteDevicePush } from './devicePushEpoch'
import {
  noteRealtimeConnected,
  noteRealtimeLost,
  noteRealtimeUpToDate,
  resetRealtimeConnection,
} from './realtimeConnectionStore'
import { api } from '../../lib/http'
import type { AutomationNotificationEvent } from '../../contracts/generated/automations'

async function probeSession(): Promise<void> {
  try {
    await api.get('/api/auth/me')
  } catch {
  }
}

export type AutomationNotification = AutomationNotificationEvent

type SignalRDiagnosticWindow = Window & {
  signalrConnected?: boolean
  __signalrDiag?: Record<string, unknown>
  __reeve_test_signalr_received__?: Record<string, number>
}

function updateSignalRDiagnostics(patch: Record<string, unknown>) {
  if (typeof window === 'undefined') return

  const diagnosticsWindow = window as SignalRDiagnosticWindow
  const current = diagnosticsWindow.__signalrDiag ?? {}
  diagnosticsWindow.__signalrDiag = {
    ...current,
    ...patch,
    updatedAtUtc: new Date().toISOString(),
  }
}

function recordTestSignalREvent(deviceId: string) {
  if (typeof window === 'undefined') return

  const w = window as SignalRDiagnosticWindow
  const counters = w.__reeve_test_signalr_received__ ?? {}
  counters[deviceId] = (counters[deviceId] ?? 0) + 1
  w.__reeve_test_signalr_received__ = counters
}

const reapplyQueues = new WeakMap<object, Array<() => void>>()
const maxQueuedReplaysPerQuery = 256

function patchCache<T>(queryKey: QueryKey, updater: (current: T | undefined) => T | undefined) {
  queryClient.setQueryData<T>(queryKey, updater)
  const query = queryClient.getQueryCache().find({ queryKey, exact: true })
  if (query?.state.fetchStatus !== 'fetching') return

  const reapply = () => {
    queryClient.setQueryData<T>(queryKey, updater)
  }
  const queued = reapplyQueues.get(query)
  if (queued) {
    if (queued.length >= maxQueuedReplaysPerQuery) queued.shift()
    queued.push(reapply)
    return
  }

  const inFlight = query.promise
  if (!inFlight) return
  const queue = [reapply]
  reapplyQueues.set(query, queue)
  const settled = () => {
    reapplyQueues.delete(query)
    for (const apply of queue) apply()
  }
  void inFlight.then(settled, settled)
}

function noteAcceptedDevicePushForDetail(
  deviceId: string,
  eventTimestamp?: string | null,
  acceptedByList = false,
): void {
  const key = queryKeys.typedDevice(deviceId)
  const current = queryClient.getQueryData<TypedDeviceDetail>(key)
  if (!current) {
    if (acceptedByList && queryClient.getQueryState(key)?.fetchStatus === 'fetching') {
      noteDevicePush(deviceId)
    }
    return
  }

  if (
    acceptedByList &&
    eventTimestamp &&
    current.capturedAtUtc &&
    new Date(eventTimestamp) < new Date(current.capturedAtUtc)
  ) {
    return
  }

  if (acceptedByList) noteDevicePush(deviceId)
}

function updateDeviceList(
  deviceId: string,
  update: (device: TypedDeviceSummary) => TypedDeviceSummary,
  eventTimestamp?: string | null,
): boolean {
  let accepted = false
  patchCache<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) => {
    if (!current) return current
    const index = current.findIndex((device) => device.id === deviceId)
    if (index === -1) return current

    const device = current[index]
    if (
      eventTimestamp &&
      device.capturedAtUtc &&
      new Date(eventTimestamp) < new Date(device.capturedAtUtc)
    ) {
      return current
    }

    accepted = true
    const next = [...current]
    next[index] = update(device)
    return next
  })
  return accepted
}

function updatePhysicalDeviceList(
  deviceSourceId: string,
  update: (source: PhysicalDeviceSummaryResponse) => PhysicalDeviceSummaryResponse,
  eventTimestamp?: string | null,
) {
  patchCache<PhysicalDeviceSummaryResponse[]>(queryKeys.physicalDevices, (current) => {
    if (!current) return current
    const index = current.findIndex((source) => source.deviceSourceId === deviceSourceId)
    if (index === -1) return current

    const source = current[index]
    if (
      eventTimestamp &&
      source.capturedAtUtc &&
      new Date(eventTimestamp) < new Date(source.capturedAtUtc)
    ) {
      return current
    }

    const next = [...current]
    next[index] = update(source)
    return next
  })
}

function readCachedPhysicalDetails(): Array<{ deviceSourceId: string; data: PhysicalDeviceDetailResponse | undefined }> {
  const entries: Array<{ deviceSourceId: string; data: PhysicalDeviceDetailResponse | undefined }> = []
  const queries = queryClient.getQueryCache().findAll({ queryKey: queryKeys.physicalDevices })
  for (const query of queries) {
    const key = query.queryKey
    if (!Array.isArray(key) || key.length !== 2) continue
    const deviceSourceId = key[1]
    if (typeof deviceSourceId !== 'string' || deviceSourceId.length === 0) continue
    entries.push({
      deviceSourceId,
      data: query.state.data as PhysicalDeviceDetailResponse | undefined,
    })
  }
  return entries
}

function mergeLogicalSnapshot(current: LogicalDevice, snapshot: LogicalDevice): LogicalDevice {
  const cached = new Map(current.sources.map((source) => [source.id, source]))
  return {
    ...snapshot,
    sources: snapshot.sources.map((source) => {
      const previous = cached.get(source.id)
      if (!previous) return source
      return {
        ...source,
        pluginTypeId: source.pluginTypeId ?? previous.pluginTypeId,
        pluginDisplayName: source.pluginDisplayName ?? previous.pluginDisplayName,
      }
    }),
  }
}

function patchHouseholdSettings(event: LogicalDeviceChangedEvent) {
  const preferences = event.snapshot.basicTilePreferences ?? null
  const serialized = JSON.stringify(preferences)
  const exclude = event.snapshot.excludeFromAverageTemperature === true
  const apply = <T extends { basicTilePreferences?: unknown; excludeFromAverageTemperature?: boolean }>(device: T): T =>
    JSON.stringify(device.basicTilePreferences ?? null) === serialized && (device.excludeFromAverageTemperature === true) === exclude
      ? device
      : { ...device, basicTilePreferences: preferences, excludeFromAverageTemperature: exclude }
  patchCache<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) => {
    if (!current?.some((device) => device.id === event.logicalDeviceId)) return current
    const next = current.map((device) => (device.id === event.logicalDeviceId ? apply(device) : device))
    return next.every((device, index) => device === current[index]) ? current : next
  })
  patchCache<TypedDeviceDetail>(queryKeys.typedDevice(event.logicalDeviceId), (current) =>
    current ? apply(current) : current,
  )
}

const LIST_REFRESH_SPREAD_MS = 5_000

function invalidateLogicalDeviceLists() {
  return Promise.all(
    queryClient
      .getQueryCache()
      .findAll({ queryKey: ['logical-devices'] })
      .map((query) => query.queryKey)
      .filter((key) => Array.isArray(key) && key.length === 2 && typeof key[1] !== 'string')
      .map((queryKey) => queryClient.invalidateQueries({ queryKey, exact: true })),
  )
}

function refetchAfterGap() {
  return Promise.all([
    queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true }),
    queryClient.invalidateQueries({ queryKey: queryKeys.typedDevicesBulk([]) }),
    queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices, exact: true }),
    invalidateLogicalDeviceLists(),
    queryClient.refetchQueries({ type: 'active', predicate: (query) => query.state.status === 'error' }),
  ])
}

function patchPhysicalLayerFromSnapshot(snapshot: LogicalDevice) {
  const sourcesById = new Map(snapshot.sources.map((source) => [source.id, source]))
  if (sourcesById.size === 0) return

  const patchFor = (entry: PhysicalDeviceSummaryResponse) => {
    const source = sourcesById.get(entry.deviceSourceId)
    if (!source) return null
    return {
      health: source.health,
      freshness: source.health === 'Offline' ? 'offline' : entry.freshness,
      priority: source.priority,
      isActiveSource: snapshot.activeSourceId === source.id,
      lastSeenAtUtc: source.lastSeenAtUtc ?? entry.lastSeenAtUtc,
      lastHeardAtUtc: source.lastHeardAtUtc ?? entry.lastHeardAtUtc,
      logicalDeviceDisplayName: snapshot.friendlyName,
      displayName: source.displayName,
      reportedName: source.reportedName ?? null,
      friendlyName: source.friendlyName ?? null,
      deviceType: source.deviceType,
    }
  }

  patchCache<PhysicalDeviceSummaryResponse[]>(queryKeys.physicalDevices, (current) => {
    if (!current) return current
    let changed = false
    const next = current.map((entry) => {
      const patch = patchFor(entry)
      if (!patch) return entry
      changed = true
      return { ...entry, ...patch }
    })
    return changed ? next : current
  })

  for (const entry of readCachedPhysicalDetails()) {
    if (!sourcesById.has(entry.deviceSourceId)) continue
    patchCache<PhysicalDeviceDetailResponse>(
      queryKeys.physicalDevice(entry.deviceSourceId),
      (current) => {
        if (!current) return current
        const patch = patchFor(current)
        return patch ? { ...current, ...patch } : current
      },
    )
  }
}

const PHYSICAL_LIST_REFETCH_WINDOW_MS = 2_000

function physicalListNeedsRefetch(snapshot: LogicalDevice) {
  const list = queryClient.getQueryData<PhysicalDeviceSummaryResponse[]>(queryKeys.physicalDevices)
  if (!list) return false
  const named = new Map(snapshot.sources.map((source) => [source.id, source]))
  const listed = new Set<string>()
  for (const entry of list) {
    const ownedHere = entry.logicalDeviceId === snapshot.id
    const source = named.get(entry.deviceSourceId)
    if (source) {
      if (!ownedHere || (entry.roomId ?? null) !== (snapshot.roomId ?? null)) return true
      if (entry.health === 'Offline' && source.health !== 'Offline') return true
      listed.add(entry.deviceSourceId)
    } else if (ownedHere) {
      return true
    }
  }
  return listed.size !== named.size
}

function patchLogicalSourceLastSeen(logicalDeviceId: string, deviceSourceId: string, seen: string | null) {
  if (!seen) return
  const key = queryKeys.logicalDevices.detail(logicalDeviceId)
  const cached = queryClient.getQueryData<LogicalDevice>(key)
  const target = cached?.sources.find((source) => source.id === deviceSourceId)
  if (!target) return
  if (target.health !== 'Online') {
    void queryClient.invalidateQueries({ queryKey: key, exact: true })
    return
  }
  patchCache<LogicalDevice>(key, (current) => {
    if (!current) return current
    const stale = (source: LogicalDevice['sources'][number]) =>
      source.id !== deviceSourceId || (source.lastSeenAtUtc != null && new Date(seen) <= new Date(source.lastSeenAtUtc))
    if (current.sources.every(stale)) return current
    return {
      ...current,
      sources: current.sources.map((source) => (stale(source) ? source : { ...source, lastSeenAtUtc: seen, lastHeardAtUtc: seen })),
    }
  })
}

type SourceFrame = Pick<
  DeviceSourceStateChangedEvent,
  'deviceId' | 'deviceSourceId' | 'capturedAtUtc' | 'lastSeenAtUtc' | 'freshness'
> & {
  state?: DeviceSourceStateChangedEvent['state']
  canonicalState?: Exclude<DeviceSourceStateChangedEvent['canonicalState'], undefined>
  deviceType?: string
}

function patchSourceCaches(frame: SourceFrame) {
  patchLogicalSourceLastSeen(frame.deviceId, frame.deviceSourceId, frame.lastSeenAtUtc)

  updatePhysicalDeviceList(
    frame.deviceSourceId,
    (source) => ({
      ...source,
      capturedAtUtc: frame.capturedAtUtc,
      lastSeenAtUtc: frame.lastSeenAtUtc ?? source.lastSeenAtUtc,
      freshness: frame.freshness,
      deviceType: frame.deviceType ?? source.deviceType,
      canonicalState: frame.canonicalState ?? source.canonicalState,
    }),
    frame.capturedAtUtc,
  )

  patchCache<PhysicalDeviceDetailResponse>(queryKeys.physicalDevice(frame.deviceSourceId), (current) => {
    if (!current) return current

    if (
      frame.capturedAtUtc &&
      current.capturedAtUtc &&
      new Date(frame.capturedAtUtc) < new Date(current.capturedAtUtc)
    ) {
      return current
    }

    return {
      ...current,
      state: frame.state ?? current.state,
      capturedAtUtc: frame.capturedAtUtc,
      lastSeenAtUtc: frame.lastSeenAtUtc ?? current.lastSeenAtUtc,
      freshness: frame.freshness,
      deviceType: frame.deviceType ?? current.deviceType,
      canonicalState: frame.canonicalState ?? current.canonicalState,
    }
  })
}

function prependOrReplaceCommand(commands: DeviceCommandLogResponse[], event: DeviceCommandStatusChangedEvent) {
  const nextCommand: DeviceCommandLogResponse = {
    id: event.commandLogId,
    commandName: event.commandName,
    status: event.status,
    payloadJson: null,
    failureReason: event.failureReason,
    createdAtUtc: event.createdAtUtc,
    completedAtUtc: event.completedAtUtc,
    requestedBy: event.requestedBy,
  }

  const existing = commands.some((command) => command.id === event.commandLogId)
  if (existing) {
    return commands.map((command) => (command.id === event.commandLogId ? nextCommand : command))
  }

  return [nextCommand, ...commands].slice(0, 8)
}

function addListDeviceIds(ids: Set<string>) {
  const list = queryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
  if (list) {
    for (const device of list) {
      ids.add(device.id)
    }
  }
}

function addDetailDeviceIds(ids: Set<string>) {
  const listKeyHead = queryKeys.typedDevices[0]
  const queries = queryClient.getQueryCache().findAll({ queryKey: [listKeyHead] })
  for (const query of queries) {
    const key = query.queryKey
    if (!Array.isArray(key) || key.length !== 2) continue
    const second = key[1]
    if (typeof second !== 'string') continue
    if (second === 'bulk') continue
    const detail = query.state.data as TypedDeviceDetail | undefined
    const detailId = detail?.id ?? second
    if (typeof detailId === 'string' && detailId.length > 0) {
      ids.add(detailId)
    }
  }
}

function isNonEmptyString(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0
}

function addPhysicalDeviceIds(ids: Set<string>) {
  const physicalList = queryClient.getQueryData<PhysicalDeviceSummaryResponse[]>(queryKeys.physicalDevices)
  if (physicalList) {
    for (const source of physicalList) {
      if (isNonEmptyString(source.logicalDeviceId)) {
        ids.add(source.logicalDeviceId)
      }
    }
  }
  for (const entry of readCachedPhysicalDetails()) {
    const logicalDeviceId = entry.data?.logicalDeviceId
    if (isNonEmptyString(logicalDeviceId)) {
      ids.add(logicalDeviceId)
    }
  }
}

function readVisibleDeviceIds(): Set<string> {
  const ids = new Set<string>()
  addListDeviceIds(ids)
  addDetailDeviceIds(ids)
  addPhysicalDeviceIds(ids)
  return ids
}

export function useDeviceRealtimeSync() {
  const user = useAuthStore((state) => state.user)

  useEffect(() => {
    if (!user) {
      return undefined
    }

    const connection = hubConnectionBuilder('/hubs/devices')
      .withAutomaticReconnect(IMMEDIATE_RECONNECT)
      .configureLogging(LogLevel.Information)
      .build()

    const availabilityAppliedAt = new Map<string, number>()
    let physicalListWindow: ReturnType<typeof setTimeout> | null = null
    let physicalListOwed = false

    const refetchPhysicalListThrottled = () => {
      if (physicalListWindow !== null) {
        physicalListOwed = true
        return
      }
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices, exact: true })
      physicalListWindow = setTimeout(() => {
        physicalListWindow = null
        if (physicalListOwed) {
          physicalListOwed = false
          refetchPhysicalListThrottled()
        }
      }, PHYSICAL_LIST_REFETCH_WINDOW_MS)
    }

    connection.on('deviceStateChanged', (event: DeviceStateChangedEvent) => {
      updateSignalRDiagnostics({
        lastEventName: 'deviceStateChanged',
        lastEventDeviceId: event.deviceId,
        lastEventAtUtc: event.capturedAtUtc ?? new Date().toISOString(),
      })
      recordTestSignalREvent(event.deviceId)
      const acceptedByList = updateDeviceList(
        event.deviceId,
        (device) => ({
          ...device,
          capturedAtUtc: event.capturedAtUtc,
          lastSeenAtUtc: event.lastSeenAtUtc,
          freshness: event.freshness,
          silent: event.silent ?? device.silent,
          deviceType: event.deviceType ?? device.deviceType,
          canonicalState: event.canonicalState ?? device.canonicalState,
        }),
        event.capturedAtUtc,
      )
      noteAcceptedDevicePushForDetail(event.deviceId, event.capturedAtUtc, acceptedByList)
      const silent = event.silent
      if (!acceptedByList && typeof silent === 'boolean') {
        updateDeviceList(event.deviceId, (device) => ({ ...device, silent }))
      }

      patchCache<TypedDeviceDetail>(queryKeys.typedDevice(event.deviceId), (current) => {
        if (!current) {
          return current
        }

        if (
          event.capturedAtUtc &&
          current.capturedAtUtc &&
          new Date(event.capturedAtUtc) < new Date(current.capturedAtUtc)
        ) {
          return current
        }

        const next = {
          ...current,
          state: event.state,
          capturedAtUtc: event.capturedAtUtc,
          lastSeenAtUtc: event.lastSeenAtUtc,
          freshness: event.freshness,
          deviceType: event.deviceType ?? current.deviceType,
          canonicalState: event.canonicalState ?? current.canonicalState,
        }
        return next
      })

      if (event.deviceSourceId) {
        patchSourceCaches({
          deviceId: event.deviceId,
          deviceSourceId: event.deviceSourceId,
          state: event.sourceState,
          canonicalState: event.sourceCanonicalState,
          capturedAtUtc: event.capturedAtUtc,
          lastSeenAtUtc: event.lastSeenAtUtc,
          freshness: event.freshness,
          deviceType: event.deviceType,
        })
      }
    })

    connection.on('deviceSourceStateChanged', (event: DeviceSourceStateChangedEvent) => {
      updateSignalRDiagnostics({
        lastEventName: 'deviceSourceStateChanged',
        lastEventDeviceId: event.deviceId,
        lastEventAtUtc: event.capturedAtUtc,
      })
      recordTestSignalREvent(event.deviceId)
      patchSourceCaches(event)
    })

    connection.on('deviceDefinitionChanged', (event: DeviceDefinitionChangedEvent) => {
      const define = <T extends TypedDeviceSummary | PhysicalDeviceSummaryResponse>(
        current: T,
        definition: Pick<DeviceDefinitionChangedEvent, 'deviceType' | 'availabilityDescriptor'>,
      ): T => ({
        ...current,
        deviceType: definition.deviceType,
        availabilityDescriptor: definition.availabilityDescriptor ?? null,
      })
      const acceptedByList = updateDeviceList(event.deviceId, (device) => define(device, event))
      noteAcceptedDevicePushForDetail(event.deviceId, null, acceptedByList)
      patchCache<TypedDeviceDetail>(queryKeys.typedDevice(event.deviceId), (current) =>
        current ? define(current, event) : current,
      )
      for (const source of event.sources) {
        updatePhysicalDeviceList(source.deviceSourceId, (entry) => define(entry, source))
        patchCache<PhysicalDeviceDetailResponse>(queryKeys.physicalDevice(source.deviceSourceId), (current) =>
          current ? define(current, source) : current,
        )
      }
    })

    connection.on('deviceAvailabilityChanged', (event: DeviceAvailabilityChangedEvent) => {
      const pushedAt = Date.parse(event.updatedAtUtc)
      if (!Number.isNaN(pushedAt)) {
        const lastApplied = availabilityAppliedAt.get(event.deviceId)
        if (lastApplied !== undefined && pushedAt < lastApplied) return
        availabilityAppliedAt.set(event.deviceId, pushedAt)
      }
      const acceptedByList = updateDeviceList(
        event.deviceId,
        (device) => ({
          ...device,
          availability: event.availability,
        }),
        event.updatedAtUtc,
      )
      noteAcceptedDevicePushForDetail(event.deviceId, event.updatedAtUtc, acceptedByList)

      patchCache<TypedDeviceDetail>(queryKeys.typedDevice(event.deviceId), (current) => {
        if (!current) return current

        if (
          event.updatedAtUtc &&
          current.capturedAtUtc &&
          new Date(event.updatedAtUtc) < new Date(current.capturedAtUtc)
        ) {
          return current
        }

        return {
          ...current,
          availability: event.availability,
        }
      })
    })

    connection.on('deviceCommandStatusChanged', (event: DeviceCommandStatusChangedEvent) => {
      patchCache<TypedDeviceDetail>(queryKeys.typedDevice(event.deviceId), (current) =>
        current
          ? {
              ...current,
              recentCommands: prependOrReplaceCommand(current.recentCommands, event),
            }
          : current,
      )

      for (const entry of readCachedPhysicalDetails()) {
        if (entry.data?.logicalDeviceId !== event.deviceId) continue
        void queryClient.invalidateQueries({
          queryKey: queryKeys.physicalDevice(entry.deviceSourceId),
          exact: true,
        })
      }
    })

    connection.on('logicalDeviceChanged', (event: LogicalDeviceChangedEvent) => {
      patchCache<LogicalDevice>(
        queryKeys.logicalDevices.detail(event.logicalDeviceId),
        (current) => (current ? mergeLogicalSnapshot(current, event.snapshot) : current),
      )
      patchCache<string | null>(
        queryKeys.logicalDevices.activeSource(event.logicalDeviceId),
        () => event.snapshot.activeSourceId ?? null,
      )
      void invalidateLogicalDeviceLists()
      patchHouseholdSettings(event)

      const physicalListStale = physicalListNeedsRefetch(event.snapshot)
      patchPhysicalLayerFromSnapshot(event.snapshot)
      if (physicalListStale) refetchPhysicalListThrottled()
      const named = new Set(event.snapshot.sources.map((source) => source.id))
      for (const entry of readCachedPhysicalDetails()) {
        if (!named.has(entry.deviceSourceId) && entry.data?.logicalDeviceId !== event.logicalDeviceId) {
          continue
        }
        void queryClient.invalidateQueries({
          queryKey: queryKeys.physicalDevice(entry.deviceSourceId),
          exact: true,
        })
      }
    })

    connection.on('logicalDeviceActiveSourceChanged', (event: LogicalDeviceActiveSourceChangedEvent) => {
      patchCache<LogicalDevice>(
        queryKeys.logicalDevices.detail(event.logicalDeviceId),
        (current) => {
          if (!current) return current
          return { ...current, activeSourceId: event.activeSourceId }
        },
      )
      patchCache<string | null>(
        queryKeys.logicalDevices.activeSource(event.logicalDeviceId),
        () => event.activeSourceId,
      )
    })

    connection.on('logicalDeviceRemoved', (event: LogicalDeviceRemovedEvent) => {
      queryClient.removeQueries({ queryKey: queryKeys.typedDevice(event.logicalDeviceId), exact: true })
      for (const entry of readCachedPhysicalDetails()) {
        if (entry.data?.logicalDeviceId !== event.logicalDeviceId) continue
        queryClient.removeQueries({
          queryKey: queryKeys.physicalDevice(entry.deviceSourceId),
          exact: true,
        })
      }

      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices })
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
    })

    connection.on('physicalDeviceRemoved', (event: PhysicalDeviceRemovedEvent) => {
      queryClient.removeQueries({ queryKey: queryKeys.physicalDevice(event.deviceSourceId), exact: true })
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      if (event.logicalDeviceRemoved) {
        void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      } else {
        void queryClient.invalidateQueries({
          queryKey: queryKeys.logicalDevices.detail(event.logicalDeviceId),
        })
      }
    })

    connection.on('deviceEventOccurred', (event: DeviceEventOccurredEvent) => {
      const domEvent = new CustomEvent<DeviceEventOccurredEvent>(`reeve:deviceEvent:${event.deviceId}`, {
        detail: event,
      })
      window.dispatchEvent(domEvent)
    })

    connection.on('notification', (event: AutomationNotification) => {
      const domEvent = new CustomEvent<AutomationNotification>('reeve:notification', { detail: event })
      window.dispatchEvent(domEvent)
    })

    connection.on('deviceModelFindingsChanged', relayDeviceModelFindingsChanged)

    let disposed = false
    let refetchTimer: ReturnType<typeof setTimeout> | null = null

    const scheduleRefetchAfterGap = () => {
      if (refetchTimer !== null || disposed) return
      refetchTimer = setTimeout(() => {
        refetchTimer = null
        void refetchAfterGap().then(() => {
          if (!disposed) noteRealtimeUpToDate()
        })
      }, Math.random() * LIST_REFRESH_SPREAD_MS)
    }

    const noteReconnected = () => {
      window.dispatchEvent(new Event('reeve:realtime-reconnected'))
      scheduleRefetchAfterGap()
    }

    const restartLoop = createRestartLoop(() => {
      void startConnection({ restart: true })
    })

    const startConnection = async ({ restart }: { restart: boolean }) => {
      updateSignalRDiagnostics({ phase: 'starting' })
      if (restart) {
        await probeSession()
        if (disposed) {
          return
        }
      }
      try {
        await connection.start()
        if (typeof window !== 'undefined') {
          ;(window as SignalRDiagnosticWindow).signalrConnected = true
        }
        updateSignalRDiagnostics({
          phase: 'connected',
          lastError: null,
        })
        if (disposed && connection.state !== HubConnectionState.Disconnected) {
          await connection.stop()
          return
        }
        noteRealtimeConnected()
        availabilityAppliedAt.clear()
        relayDeviceHubConnected()
        for (const deviceId of readVisibleDeviceIds()) {
          void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(deviceId) })
        }
        if (restart) {
          noteReconnected()
        } else {
          noteRealtimeUpToDate()
        }
      } catch (error) {
        if (disposed) {
          return
        }

        const message = error instanceof Error ? error.message : String(error)
        console.error('SignalR connection error:', message)
        updateSignalRDiagnostics({ phase: 'start-failed', lastError: message })
        restartLoop.schedule()
      }
    }

    connection.onreconnecting((error) => {
      console.warn('SignalR reconnecting:', error?.message)
      noteRealtimeLost()
      void probeSession()
      if (typeof window !== 'undefined') {
        ;(window as SignalRDiagnosticWindow).signalrConnected = false
      }
      updateSignalRDiagnostics({
        phase: 'reconnecting',
        lastError: error?.message ?? null,
      })
    })

    connection.onreconnected(() => {
      noteRealtimeConnected()
      if (typeof window !== 'undefined') {
        ;(window as SignalRDiagnosticWindow).signalrConnected = true
      }
      updateSignalRDiagnostics({
        phase: 'reconnected',
        lastError: null,
      })
      availabilityAppliedAt.clear()
      relayDeviceHubConnected()
      for (const deviceId of readVisibleDeviceIds()) {
        void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(deviceId) })
      }
      noteReconnected()
    })

    connection.onclose((error) => {
      if (!disposed) noteRealtimeLost()
      if (typeof window !== 'undefined') {
        ;(window as SignalRDiagnosticWindow).signalrConnected = false
      }
      updateSignalRDiagnostics({
        phase: 'closed',
        lastError: error?.message ?? null,
      })
      if (error) {
        console.error('SignalR connection closed with error:', error.message)
      }
      restartLoop.schedule()
    })

    noteRealtimeLost()
    void startConnection({ restart: false })

    return () => {
      disposed = true
      restartLoop.cancel()
      resetRealtimeConnection()
      if (refetchTimer !== null) clearTimeout(refetchTimer)
      if (physicalListWindow !== null) clearTimeout(physicalListWindow)
      if (connection.state !== HubConnectionState.Disconnected) {
        void connection.stop().catch(() => undefined)
      }
    }
  }, [user])
}
