import type { HubConnection } from '@microsoft/signalr'
import type { QueryKey } from '@tanstack/react-query'
import type {
  DeviceSourceStateChangedEvent,
  DeviceStateChangedEvent,
} from '../../contracts/deviceContracts'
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
import { isDeviceEntry, patchDevice, replayAfterRead, type Device } from './deviceStore'
import { recordPress } from './pressRecord'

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

function patchCache<T>(queryKey: QueryKey, updater: (current: T | undefined) => T | undefined) {
  const apply = () => {
    queryClient.setQueryData<T>(queryKey, updater)
  }
  apply()
  replayAfterRead(queryClient.getQueryCache().find({ queryKey, exact: true }), apply)
}

function isOlder(timestamp: string | null | undefined, than: string | null | undefined): boolean {
  return Boolean(timestamp && than && new Date(timestamp) < new Date(than))
}

function fromAnotherSource(device: Device, event: DeviceStateChangedEvent): boolean {
  return Boolean(device.activeSourceId && event.deviceSourceId && device.activeSourceId !== event.deviceSourceId)
}

function readAgain(deviceId: string): void {
  void queryClient.refetchQueries({ queryKey: queryKeys.typedDevice(deviceId), exact: true }, { cancelRefetch: false })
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

export function attachDeviceValues(connection: HubConnection, updateDiagnostics: (patch: Record<string, unknown>) => void) {
  const availabilityAppliedAt = new Map<string, number>()

  connection.on('deviceStateChanged', (event: DeviceStateChangedEvent) => {
    updateDiagnostics({
      lastEventName: 'deviceStateChanged',
      lastEventDeviceId: event.deviceId,
      lastEventAtUtc: event.capturedAtUtc ?? new Date().toISOString(),
    })
    recordTestSignalREvent(event.deviceId)
    patchDevice(queryClient, event.deviceId, (device) => {
      if (fromAnotherSource(device, event)) {
        readAgain(event.deviceId)
        return device
      }
      if (isOlder(event.capturedAtUtc, device.capturedAtUtc)) {
        return typeof event.silent === 'boolean' ? { ...device, silent: event.silent } : device
      }
      return {
        ...device,
        capturedAtUtc: event.capturedAtUtc,
        lastSeenAtUtc: event.lastSeenAtUtc,
        freshness: event.freshness,
        silent: event.silent ?? device.silent,
        deviceType: event.deviceType ?? device.deviceType,
        canonicalState: event.canonicalState ?? device.canonicalState,
        ...(device.details && { details: { ...device.details, state: event.state } }),
      }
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
    patchDevice(queryClient, event.deviceId, (device) =>
      isOlder(event.updatedAtUtc, device.capturedAtUtc) ? device : { ...device, availability: event.availability },
    )
  })

  connection.on('deviceCommandStatusChanged', (event: DeviceCommandStatusChangedEvent) => {
    patchDevice(queryClient, event.deviceId, (device) =>
      device.details
        ? {
            ...device,
            details: {
              ...device.details,
              recentCommands: prependOrReplaceCommand(device.details.recentCommands, event),
            },
          }
        : device,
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
    patchDevice(queryClient, event.deviceId, (device) => recordPress(device, event))
    const domEvent = new CustomEvent<DeviceEventOccurredEvent>(`reeve:deviceEvent:${event.deviceId}`, {
      detail: event,
    })
    window.dispatchEvent(domEvent)
  })

  return {
    forgetAvailabilityStamps: () => availabilityAppliedAt.clear(),
    readDeviceDetailsAgain: () => { void queryClient.invalidateQueries({ predicate: isDeviceEntry }) },
  }
}
