import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import {
  isViewMode,
  readCachedViewMode,
  resolveViewMode,
  VIEW_MODE_STORAGE_KEY,
  writeCachedViewMode,
  type ViewMode,
} from './viewMode'

describe('isViewMode', () => {
  it('is true for the two valid modes', () => {
    expect(isViewMode('basic')).toBe(true)
    expect(isViewMode('advanced')).toBe(true)
  })

  it('is false for absent, null, or unrecognised values', () => {
    expect(isViewMode(undefined)).toBe(false)
    expect(isViewMode(null)).toBe(false)
    expect(isViewMode('nonsense')).toBe(false)
    expect(isViewMode('BASIC')).toBe(false)
    expect(isViewMode(1)).toBe(false)
    expect(isViewMode({})).toBe(false)
  })
})

describe('resolveViewMode', () => {
  it('resolves advanced from customProperties.viewMode === "advanced"', () => {
    expect(resolveViewMode({ viewMode: 'advanced' })).toBe('advanced')
  })

  it('resolves basic from customProperties.viewMode === "basic"', () => {
    expect(resolveViewMode({ viewMode: 'basic' })).toBe('basic')
  })

  it.each<[string, Record<string, unknown> | null | undefined]>([
    ['the bag is undefined (no server preference)', undefined],
    ['the bag is null', null],
    ['the bag has no viewMode key', {}],
    ['viewMode is an unrecognised string', { viewMode: 'nonsense' }],
    ['viewMode is a number', { viewMode: 42 }],
    ['viewMode is null', { viewMode: null }],
  ])('resolves basic when %s', (_case, bag) => {
    expect(resolveViewMode(bag)).toBe('basic')
  })

  it('ignores sibling customProperties keys and reads only viewMode', () => {
    expect(
      resolveViewMode({ 'onboarding.checklistDismissed': true, viewMode: 'advanced' }),
    ).toBe('advanced')
  })
})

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

describe('view-mode cache round-trip', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('writes under the reeve.viewMode key', () => {
    writeCachedViewMode('advanced')
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    expect(VIEW_MODE_STORAGE_KEY).toBe('reeve.viewMode')
  })

  it('round-trips every mode: read returns exactly what was written', () => {
    const modes: ViewMode[] = ['basic', 'advanced']
    for (const mode of modes) {
      writeCachedViewMode(mode)
      expect(readCachedViewMode()).toBe(mode)
    }
  })

  it('reads basic when the cache is absent', () => {
    expect(readCachedViewMode()).toBe('basic')
  })

  it('reads basic when the cache holds an unrecognised value', () => {
    storage.setItem(VIEW_MODE_STORAGE_KEY, 'nonsense')
    expect(readCachedViewMode()).toBe('basic')
  })
})

describe('storage failures degrade to basic', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('readCachedViewMode returns basic and does not throw when getItem throws', () => {
    vi.stubGlobal('localStorage', {
      ...createMemoryStorage(),
      getItem: () => {
        throw new DOMException('storage blocked', 'SecurityError')
      },
    })
    expect(() => readCachedViewMode()).not.toThrow()
    expect(readCachedViewMode()).toBe('basic')
  })

  it('writeCachedViewMode swallows the error and does not throw when setItem throws', () => {
    vi.stubGlobal('localStorage', {
      ...createMemoryStorage(),
      setItem: () => {
        throw new DOMException('quota exceeded', 'QuotaExceededError')
      },
    })
    expect(() => writeCachedViewMode('advanced')).not.toThrow()
  })
})
