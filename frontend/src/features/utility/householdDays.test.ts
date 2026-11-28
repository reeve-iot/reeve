import { describe, expect, it } from 'vitest'
import { addDays, dayInZone, startOfDayInZone } from './householdDays'

describe('household days', () => {
  it.each([
    ['2026-01-15', 'Europe/Warsaw', '2026-01-14T23:00:00.000Z'],
    ['2026-07-15', 'Europe/Warsaw', '2026-07-14T22:00:00.000Z'],
    ['2026-03-29', 'Europe/Warsaw', '2026-03-28T23:00:00.000Z'],
    ['2026-03-30', 'Europe/Warsaw', '2026-03-29T22:00:00.000Z'],
    ['2026-07-15', 'America/New_York', '2026-07-15T04:00:00.000Z'],
    ['2026-07-15', 'Pacific/Kiritimati', '2026-07-14T10:00:00.000Z'],
  ])('starts %s at the midnight of %s', (day, zone, expected) => {
    expect(startOfDayInZone(day, zone)?.toISOString()).toBe(expected)
  })

  it.each([
    ['2026-09-06', 'America/Santiago', '2026-09-06T04:00:00.000Z'],
    ['2026-09-07', 'America/Santiago', '2026-09-07T03:00:00.000Z'],
  ])('starts %s in %s at the first instant after a skipped midnight', (day, zone, expected) => {
    const start = startOfDayInZone(day, zone)!

    expect(start.toISOString()).toBe(expected)
    expect(dayInZone(start, zone)).toBe(day)
    expect(dayInZone(new Date(start.getTime() - 1000), zone)).toBe(addDays(day, -1))
  })

  it('names the day the household is in, not the browser', () => {
    const instant = new Date('2026-07-14T23:30:00Z')

    expect(dayInZone(instant, 'Europe/Warsaw')).toBe('2026-07-15')
    expect(dayInZone(instant, 'America/New_York')).toBe('2026-07-14')
  })

  it('round-trips a day through its start', () => {
    const start = startOfDayInZone('2026-10-25', 'Europe/Warsaw')!

    expect(dayInZone(start, 'Europe/Warsaw')).toBe('2026-10-25')
    expect(dayInZone(new Date(start.getTime() - 1000), 'Europe/Warsaw')).toBe('2026-10-24')
  })

  it('moves across month and year ends', () => {
    expect(addDays('2026-12-31', 1)).toBe('2027-01-01')
    expect(addDays('2026-03-01', -1)).toBe('2026-02-28')
  })

  it('refuses text that is not a day', () => {
    expect(startOfDayInZone('', 'Europe/Warsaw')).toBeNull()
    expect(startOfDayInZone('15.07.2026', 'Europe/Warsaw')).toBeNull()
  })
})
