import { afterEach, describe, it, expect, vi } from 'vitest'
import { epochSecondsToLocalInputValue, formatHelperValueForDisplay, formatInstantForDisplay } from './helperContracts'

describe('formatHelperValueForDisplay', () => {
  it('unwraps a boolean envelope to the bare scalar (false, not {"value":false})', () => {
    expect(formatHelperValueForDisplay('{"value":false}')).toBe('false')
    expect(formatHelperValueForDisplay('{"value":true}')).toBe('true')
  })

  it('unwraps a numeric/counter envelope to the bare scalar (0, not {"value":0})', () => {
    expect(formatHelperValueForDisplay('{"value":0}')).toBe('0')
    expect(formatHelperValueForDisplay('{"value":42}')).toBe('42')
  })

  it('unwraps a string envelope to the bare string', () => {
    expect(formatHelperValueForDisplay('{"value":"on"}')).toBe('on')
  })

  it('leaves a bare scalar untouched (no envelope to unwrap)', () => {
    expect(formatHelperValueForDisplay('false')).toBe('false')
    expect(formatHelperValueForDisplay('true')).toBe('true')
    expect(formatHelperValueForDisplay('0')).toBe('0')
    expect(formatHelperValueForDisplay('42')).toBe('42')
  })

  it('falls back to the raw string for a non-JSON value, and renders empty for an absent value', () => {
    expect(formatHelperValueForDisplay('pending')).toBe('pending')
    expect(formatHelperValueForDisplay('')).toBe('')
    expect(formatHelperValueForDisplay(null)).toBe('')
    expect(formatHelperValueForDisplay(undefined)).toBe('')
  })
})

describe('formatInstantForDisplay', () => {
  const seconds = String(Math.floor(new Date('2026-03-05T18:05:09').getTime() / 1000))

  afterEach(() => {
    vi.useRealTimers()
  })

  it('shows what the helper stores: seconds for second precision, the day alone for date precision', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-10-27T12:00:00'))
    expect(formatInstantForDisplay(seconds, 'minute')).toBe('Mar 5, 18:05')
    expect(formatInstantForDisplay(seconds, 'second')).toBe('Mar 5, 2026, 18:05:09')
    expect(formatInstantForDisplay(seconds, 'date')).toBe('Mar 5, 2026')
  })
})

describe('an instant with no value', () => {
  it('stays empty rather than reading as the start of 1970', () => {
    expect(epochSecondsToLocalInputValue('', 'minute')).toBe('')
    expect(epochSecondsToLocalInputValue('  ', 'date')).toBe('')
    expect(epochSecondsToLocalInputValue(null)).toBe('')
    expect(formatInstantForDisplay('', 'minute')).toBe('')
  })
})
