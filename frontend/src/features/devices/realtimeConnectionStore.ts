import { create } from 'zustand'

interface RealtimeConnectionState {
  connected: boolean
  upToDateUntil: number | null
}

const initialState: RealtimeConnectionState = { connected: false, upToDateUntil: null }

export const useRealtimeConnectionStore = create<RealtimeConnectionState>(() => initialState)

export function noteRealtimeLost(): void {
  useRealtimeConnectionStore.setState((state) => ({
    connected: false,
    upToDateUntil: state.upToDateUntil ?? Date.now(),
  }))
}

export function noteRealtimeConnected(): void {
  useRealtimeConnectionStore.setState({ connected: true })
}

export function noteRealtimeUpToDate(): void {
  useRealtimeConnectionStore.setState((state) => (state.connected ? { upToDateUntil: null } : state))
}

export function resetRealtimeConnection(): void {
  useRealtimeConnectionStore.setState(initialState)
}
