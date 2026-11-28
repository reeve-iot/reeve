import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  DIAGNOSTICS_STORAGE_KEY,
  countStateFields,
  readExpandedBlocks,
  writeExpandedBlocks,
} from './diagnosticsBlocks'

afterEach(() => {
  vi.restoreAllMocks()
  window.localStorage.clear()
})

describe('expanded Diagnostics blocks', () => {
  it('reads back the blocks that were written', () => {
    writeExpandedBlocks(new Set(['raw-state', 'recent-commands']))

    expect([...readExpandedBlocks()].sort()).toEqual(['raw-state', 'recent-commands'])
  })

  it('starts with every block collapsed when nothing is stored or the stored value is not a list of ids', () => {
    expect(readExpandedBlocks().size).toBe(0)

    window.localStorage.setItem(DIAGNOSTICS_STORAGE_KEY, '{"raw-state":true}')
    expect(readExpandedBlocks().size).toBe(0)

    window.localStorage.setItem(DIAGNOSTICS_STORAGE_KEY, 'not json')
    expect(readExpandedBlocks().size).toBe(0)

    window.localStorage.setItem(DIAGNOSTICS_STORAGE_KEY, '["raw-state", 7, null]')
    expect([...readExpandedBlocks()]).toEqual(['raw-state'])
  })

  it('works without storage: reads come back empty and writes do not throw', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new DOMException('blocked', 'SecurityError')
    })
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('quota', 'QuotaExceededError')
    })

    expect(readExpandedBlocks().size).toBe(0)
    expect(() => writeExpandedBlocks(new Set(['raw-state']))).not.toThrow()
  })
})

describe('countStateFields', () => {
  it('counts the top-level fields of a state object', () => {
    expect(countStateFields({ state: 'ON', brightness: 80, nested: { a: 1, b: 2 } })).toBe(3)
    expect(countStateFields({})).toBe(0)
  })

  it('has nothing to count when no state payload was reported', () => {
    expect(countStateFields(null)).toBeUndefined()
    expect(countStateFields(undefined)).toBeUndefined()
    expect(countStateFields('ON')).toBeUndefined()
    expect(countStateFields([1, 2])).toBeUndefined()
  })
})
