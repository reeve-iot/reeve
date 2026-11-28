import { create } from 'zustand'

import { readCachedViewMode, writeCachedViewMode, type ViewMode } from './viewMode'

interface ViewModeState {
  mode: ViewMode

  setMode: (mode: ViewMode) => void
}

export const useViewModeStore = create<ViewModeState>((set) => ({
  mode: readCachedViewMode(),

  setMode: (mode) => {
    writeCachedViewMode(mode)
    set({ mode })
  },
}))

export interface ViewModeGuards {
  hasReconciled: boolean
  userInteracted: boolean
  hasDeferredWrite: boolean
}

export const viewModeGuards: ViewModeGuards = {
  hasReconciled: false,
  userInteracted: false,
  hasDeferredWrite: false,
}

export function resetViewModeStore() {
  viewModeGuards.hasReconciled = false
  viewModeGuards.userInteracted = false
  viewModeGuards.hasDeferredWrite = false
  useViewModeStore.setState({ mode: readCachedViewMode() })
}
