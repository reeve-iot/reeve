import type { HubConnection } from '@microsoft/signalr'
import type { Query, QueryKey } from '@tanstack/react-query'
import type {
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
} from '../../contracts/generated/devices'
import type { PhysicalDeviceDetailResponse, PhysicalDeviceSummaryResponse } from '../../contracts/physicalDevices'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { noteDevicePush } from './devicePushEpoch'

type TestSignalRWindow = Window & {
  __reeve_test_signalr_received__?: Record<string, number>
}

function recordTestSignalREvent(deviceId: string) {
  if (typeof window === 'undefined') return

  const w = window as TestSignalRWindow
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

function isDeviceDetail(query: Query): boolean {
  const [head, id] = query.queryKey
  return query.queryKey.length === 2 && head === queryKeys.typedDevices[0] && id !== 'bulk'
}

export function attachDeviceValues(connection: HubConnection, updateDiagnostics: (patch: Record<string, unknown>) => void) {
  const availabilityAppliedAt = new Map<string, number>()

    connection.on('deviceStateChanged', (event: DeviceStateChangedEvent) => {
      updateDiagnostics({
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
      updateDiagnostics({
        lastEventName: 'deviceSourceStateChanged',
        lastEventDeviceId: event.deviceId,
        lastEventAtUtc: event.capturedAtUtc,
      })
      recordTestSignalREvent(event.deviceId)
      patchSourceCaches(event)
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

    connection.on('deviceEventOccurred', (event: DeviceEventOccurredEvent) => {
      const domEvent = new CustomEvent<DeviceEventOccurredEvent>(`reeve:deviceEvent:${event.deviceId}`, {
        detail: event,
      })
      window.dispatchEvent(domEvent)
    })

  return {
    forgetAvailabilityStamps: () => availabilityAppliedAt.clear(),
    readDeviceDetailsAgain: () => { void queryClient.invalidateQueries({ predicate: isDeviceDetail }) },
  }
}
