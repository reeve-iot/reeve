import { afterEach, describe, expect, it, vi } from 'vitest'
import { formatTimestamp } from './formatDate'

const NOW = new Date('2026-10-27T12:00:00Z').getTime()
const ago = (ms: number) => new Date(NOW - ms).toISOString()
const MIN = 60_000
const HOUR = 60 * MIN

describe('formatTimestamp', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it.each([
    [null, '—'],
    [undefined, '—'],
    ['', '—'],
    ['not a date', '—'],
  ])('shows the fallback for %j', (value, expected) => {
    expect(formatTimestamp(value, { now: NOW })).toBe(expected)
  })

  it('shows the caller fallback', () => {
    expect(formatTimestamp(null, { fallback: 'never' })).toBe('never')
  })

  it('reads relative for the first 24 hours', () => {
    expect(formatTimestamp(ago(20_000), { now: NOW })).toBe('just now')
    expect(formatTimestamp(ago(5 * MIN), { now: NOW })).toBe('5 min ago')
    expect(formatTimestamp(ago(59 * MIN + 59_000), { now: NOW })).toBe('59 min ago')
    expect(formatTimestamp(ago(2 * HOUR), { now: NOW })).toBe('2 hr ago')
    expect(formatTimestamp(ago(23 * HOUR + 59 * MIN), { now: NOW })).toBe('23 hr ago')
  })

  it('switches to the absolute form at 24 hours, in English, with no year in the current one', () => {
    const text = formatTimestamp(ago(24 * HOUR), { now: NOW })
    expect(text).toMatch(/^Oct 2[67], \d{2}:\d{2}$/)
  })

  it('adds the year when the instant is not in the current year', () => {
    expect(formatTimestamp('2025-06-15T12:00:00Z', { now: NOW })).toMatch(/^Jun 1[56], 2025, \d{2}:\d{2}$/)
  })

  it('judges the year in the zone it formats in', () => {
    const lateDecember = new Date('2025-12-31T23:30:00Z').getTime()
    const options = { variant: 'absolute', now: lateDecember + 60 * MIN, timeZone: 'Pacific/Kiritimati' } as const
    expect(formatTimestamp(lateDecember, options)).toBe('Jan 1, 13:30')
  })

  it('never reads a negative span when the viewer clock is behind the server', () => {
    expect(formatTimestamp(new Date(NOW + 2 * HOUR).toISOString(), { now: NOW })).toBe('just now')
  })

  it('keeps a 24-hour clock', () => {
    expect(formatTimestamp('2026-03-05T00:05:00', { variant: 'absolute', now: NOW })).toBe('Mar 5, 00:05')
    expect(formatTimestamp('2026-03-05T18:05:00', { variant: 'absolute', now: NOW })).toBe('Mar 5, 18:05')
  })

  describe('variants', () => {
    const recent = ago(5 * MIN)

    it('absolute is never relative', () => {
      expect(formatTimestamp(recent, { variant: 'absolute', now: NOW })).toMatch(/^Oct 2[78], \d{2}:\d{2}$/)
    })

    it('precise carries the year and the seconds', () => {
      expect(formatTimestamp('2026-03-05T18:05:09', { variant: 'precise', now: NOW })).toBe('Mar 5, 2026, 18:05:09')
    })

    it('time is the clock time alone', () => {
      expect(formatTimestamp('2026-03-05T18:05:09', { variant: 'time', now: NOW })).toBe('18:05')
    })

    it('timeSeconds is the clock time with seconds', () => {
      expect(formatTimestamp('2026-03-05T18:05:09', { variant: 'timeSeconds', now: NOW })).toBe('18:05:09')
    })

    it('date is the calendar day with its year', () => {
      expect(formatTimestamp('2026-03-05T18:05:09', { variant: 'date', now: NOW })).toBe('Mar 5, 2026')
    })

    it('trace adds milliseconds', () => {
      expect(formatTimestamp('2026-03-05T18:05:09.042', { variant: 'trace', now: NOW })).toBe('18:05:09.042')
    })
  })

  it('reads the clock when no reference instant is given', () => {
    vi.useFakeTimers()
    vi.setSystemTime(NOW)
    expect(formatTimestamp(ago(3 * MIN))).toBe('3 min ago')
  })
})
