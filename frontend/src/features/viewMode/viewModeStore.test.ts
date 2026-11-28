import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { VIEW_MODE_STORAGE_KEY, type ViewMode } from './viewMode'
import { resetViewModeStore, useViewModeStore, viewModeGuards } from './viewModeStore'

function createMemoryStorage(): Storage {
  const map = new Map<string, string>()
  return {
    get length() {
      return map.size
    },
    clear: () => map.clear(),
    getItem: (key: string) => (map.has(key) ? (map.get(key) as string) : null),
    key: (index: number) => Array.from(map.keys())[index] ?? null,
    removeItem: (key: string) => {
      map.delete(key)
    },
    setItem: (key: string, value: string) => {
      map.set(key, value)
    },
  }
}

describe('viewModeStore', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    resetViewModeStore()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  describe('default mode', () => {
    it('defaults to basic on an empty cache', () => {
      expect(useViewModeStore.getState().mode).toBe('basic')
    })

    it('defaults to basic and does not throw when storage access is blocked', () => {
      vi.stubGlobal('localStorage', {
        ...createMemoryStorage(),
        getItem: () => {
          throw new DOMException('storage blocked', 'SecurityError')
        },
      })
      expect(() => resetViewModeStore()).not.toThrow()
      expect(useViewModeStore.getState().mode).toBe('basic')
    })
  })

  describe('setMode', () => {
    it('setMode writes the mode to the cache', () => {
      useViewModeStore.getState().setMode('advanced')
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    })

    it('setMode updates the store state', () => {
      useViewModeStore.getState().setMode('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it('setMode round-trips both modes through state and cache', () => {
      const modes: ViewMode[] = ['advanced', 'basic', 'advanced']
      for (const mode of modes) {
        useViewModeStore.getState().setMode(mode)
        expect(useViewModeStore.getState().mode).toBe(mode)
        expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe(mode)
      }
    })
  })

  describe('seeds mode from the cache on reset', () => {
    it('seeds advanced when the cache holds advanced', () => {
      storage.setItem(VIEW_MODE_STORAGE_KEY, 'advanced')
      resetViewModeStore()
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it('re-reads the cache rather than preserving the current state', () => {
      useViewModeStore.getState().setMode('advanced')
      storage.setItem(VIEW_MODE_STORAGE_KEY, 'basic')
      resetViewModeStore()
      expect(useViewModeStore.getState().mode).toBe('basic')
    })

    it('seeds basic when the cache was cleared after an advanced session', () => {
      useViewModeStore.getState().setMode('advanced')
      storage.clear()
      resetViewModeStore()
      expect(useViewModeStore.getState().mode).toBe('basic')
    })
  })

  describe('bootstrap guards', () => {
    it('resetViewModeStore re-arms guards that a previous session latched', () => {
      viewModeGuards.hasReconciled = true
      viewModeGuards.userInteracted = true
      viewModeGuards.hasDeferredWrite = true

      resetViewModeStore()

      expect(viewModeGuards.hasReconciled).toBe(false)
      expect(viewModeGuards.userInteracted).toBe(false)
      expect(viewModeGuards.hasDeferredWrite).toBe(false)
    })
  })
})
