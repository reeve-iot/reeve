import { describe, expect, it } from 'vitest'

import { formatStartDate, greetingForHour, hourInZone, usableTimeZone } from './startGreeting'

describe('greetingForHour', () => {
  it.each([
    [0, 'Good night'],
    [2, 'Good night'],
    [4, 'Good night'],
    [5, 'Good morning'],
    [11, 'Good morning'],
    [12, 'Good afternoon'],
    [17, 'Good afternoon'],
    [18, 'Good evening'],
    [21, 'Good evening'],
    [22, 'Good night'],
    [23, 'Good night'],
  ])('greets hour %i with %s', (hour, expected) => {
    expect(greetingForHour(hour)).toBe(expected)
  })
})

describe('the household zone', () => {
  const instant = new Date('2026-01-15T23:02:00Z')

  it('reads the hour in the given zone, not the browser zone', () => {
    expect(hourInZone(instant, 'Europe/Warsaw')).toBe(0)
    expect(hourInZone(instant, 'America/New_York')).toBe(18)
    expect(hourInZone(instant, 'Etc/UTC')).toBe(23)
  })

  it('greets just after midnight with the night greeting rather than the evening one', () => {
    expect(greetingForHour(hourInZone(instant, 'Europe/Warsaw'))).toBe('Good night')
  })

  it('shows the date of the household zone, which can be a day ahead of another', () => {
    expect(formatStartDate(instant, 'Europe/Warsaw')).toBe('Friday, January 16')
    expect(formatStartDate(instant, 'America/New_York')).toBe('Thursday, January 15')
  })

  it('falls back to the browser zone for a missing or unreadable zone name', () => {
    expect(usableTimeZone(undefined)).toBeUndefined()
    expect(usableTimeZone('  ')).toBeUndefined()
    expect(usableTimeZone('Not/AZone')).toBeUndefined()
    expect(usableTimeZone(' Europe/Paris ')).toBe('Europe/Paris')
  })
})
