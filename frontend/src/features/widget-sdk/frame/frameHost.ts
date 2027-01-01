import type { DeviceRef, DeviceView, HostDeviceView } from '../contract/refs'
import type { Snapshot, Stop } from '../contract/sdk'
import { legacyValue } from './legacyValue'
import type { FrameAction, HistoryQuestion } from './messages'

export interface FrameHost {
  watchDevice: (deviceId: string, listener: (snapshot: Snapshot<DeviceView>) => void) => Stop
  watchValue: (deviceId: string, key: string, listener: (snapshot: Snapshot<unknown>) => void) => Stop
  query: (question: HistoryQuestion) => Promise<unknown>
  act: (action: FrameAction) => Promise<unknown>
}

export interface ViewerHost {
  watch: (ref: DeviceRef, listener: (snapshot: Snapshot<HostDeviceView>) => void) => Stop
  query: (question: HistoryQuestion) => Promise<unknown>
  act: (action: FrameAction) => Promise<unknown>
}

function frameView(view: HostDeviceView): DeviceView {
  const { id, name, roomId, roomName, type, availability, freshness, silent, canControl, descriptor, values } = view
  return { id, name, roomId, roomName, type, availability, freshness, silent, canControl, descriptor, values }
}

function mapReady<T, V>(snapshot: Snapshot<T>, map: (value: T) => V): Snapshot<V> {
  return snapshot.status === 'ready' ? { ...snapshot, value: map(snapshot.value) } : snapshot
}

export function frameHostOf(viewer: ViewerHost): FrameHost {
  return {
    watchDevice: (id, listener) =>
      viewer.watch({ kind: 'device', id }, (snapshot) => listener(mapReady(snapshot, frameView))),
    watchValue: (id, key, listener) =>
      viewer.watch({ kind: 'device', id }, (snapshot) =>
        listener(mapReady(snapshot, (view) => legacyValue(view.model, key))),
      ),
    query: (question) => viewer.query(question),
    act: (action) => viewer.act(action),
  }
}
