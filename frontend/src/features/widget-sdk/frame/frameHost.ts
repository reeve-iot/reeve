import { replaceEqualDeep } from '@tanstack/react-query'
import type { CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { getDeclaredCanonicalChannels } from '../../devices/controls/capabilityRendering'
import type {
  DeviceCapability,
  DeviceRef,
  DeviceValue,
  DeviceView,
  HistoryAnswer,
  HistoryQuestion,
  Snapshot,
  Stop,
} from '../contract/frame'
import type { HostDeviceView } from '../contract/refs'
import { legacyValue } from './legacyValue'
import type { FrameAction } from './messages'

export interface FrameHost {
  watchDevice: (deviceId: string, listener: (snapshot: Snapshot<DeviceView>) => void) => Stop
  watchValue: (deviceId: string, key: string, listener: (snapshot: Snapshot<unknown>) => void) => Stop
  query: (question: HistoryQuestion) => Promise<HistoryAnswer>
  act: (action: FrameAction) => Promise<unknown>
}

export interface ViewerHost {
  watch: (ref: DeviceRef, listener: (snapshot: Snapshot<HostDeviceView>) => void) => Stop
  query: (question: HistoryQuestion) => Promise<HistoryAnswer>
  act: (action: FrameAction) => Promise<unknown>
}

function frameAvailability(availability: string): DeviceView['availability'] {
  switch (availability) {
    case 'Online':
    case 'Offline':
      return availability
    case 'Orphaned':
      return 'Offline'
    default:
      return 'Unknown'
  }
}

function frameCapability(capability: CapabilityAvailability): DeviceCapability {
  const { key, kind, label, controllable, isCritical } = capability
  const common = { key, kind, label, controllable, isCritical }
  switch (capability.kind) {
    case 'Number': {
      const { unit, min, max, step } = capability
      return { ...common, unit, min, max, step }
    }
    case 'Enum':
    case 'OpenEnum':
    case 'TokenSet':
      return { ...common, allowedTokens: capability.allowedTokens }
    case 'Channel':
      return {
        ...common,
        channels: getDeclaredCanonicalChannels(capability).map(({ index, label, controllable }) => ({
          number: index,
          label,
          controllable,
        })),
      }
    default:
      return common
  }
}

function frameValue(value: DeviceValue): DeviceValue {
  if (typeof value !== 'object') return value
  const { red, green, blue } = value
  return { red, green, blue }
}

function frameView(view: HostDeviceView): DeviceView {
  const { id, name, roomId, roomName, type, availability, silent, canControl, descriptor, values } = view
  return {
    id,
    name,
    roomId,
    roomName,
    type,
    availability: frameAvailability(availability),
    silent,
    canControl,
    capabilities: (descriptor?.capabilities ?? []).map(frameCapability),
    values: Object.fromEntries(Object.entries(values).map(([key, value]) => [key, frameValue(value)])),
  }
}

export function frameHistory({ fromUtc, toUtc, telemetry, stateEvents }: HistoryAnswer): HistoryAnswer {
  return {
    fromUtc,
    toUtc,
    telemetry: telemetry.map(({ recordedAtUtc, metricName, unit, numericValue, textValue, boolValue }) => ({
      recordedAtUtc,
      metricName,
      unit,
      numericValue,
      textValue,
      boolValue,
    })),
    stateEvents: stateEvents.map(({ occurredAtUtc, stateProperty, previousValue, newValue }) => ({
      occurredAtUtc,
      stateProperty,
      previousValue,
      newValue,
    })),
  }
}

function mapReady<T, V>(snapshot: Snapshot<T>, map: (value: T) => V): Snapshot<V> {
  return snapshot.status === 'ready' ? { ...snapshot, value: map(snapshot.value) } : snapshot
}

function publicSnapshot(snapshot: Snapshot<HostDeviceView>): Snapshot<DeviceView> {
  return mapReady(snapshot, frameView)
}

function legacySnapshot(snapshot: Snapshot<HostDeviceView>, key: string): Snapshot<unknown> {
  if (snapshot.status !== 'ready') return snapshot
  const { canonicalState, details } = snapshot.value.model
  if (!details) return { status: 'loading' }
  return { ...snapshot, value: legacyValue({ canonicalState, state: details.state }, key) }
}

function onChange<T>(listener: (next: T) => void): (next: T) => void {
  let last: { sent: T } | null = null
  return (next) => {
    if (last && replaceEqualDeep(last.sent, next) === last.sent) return
    last = { sent: next }
    listener(next)
  }
}

export function frameHostOf(viewer: ViewerHost): FrameHost {
  return {
    watchDevice: (id, listener) => {
      const changed = onChange(listener)
      return viewer.watch({ kind: 'device', id }, (snapshot) => changed(publicSnapshot(snapshot)))
    },
    watchValue: (id, key, listener) =>
      viewer.watch({ kind: 'device', id }, (snapshot) =>
        listener(legacySnapshot(snapshot, key)),
      ),
    query: (question) => viewer.query(question),
    act: (action) => viewer.act(action),
  }
}
