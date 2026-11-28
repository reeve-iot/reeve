const DAY = /^(\d{4})-(\d{2})-(\d{2})$/
const SKIPPED_MIDNIGHT_LOOKBACK_MS = 6 * 60 * 60 * 1000

function pad(n: number): string {
  return String(n).padStart(2, '0')
}

function wallClockAsUtc(instant: number, timeZone: string | undefined): number {
  const parts = new Intl.DateTimeFormat('en-US', {
    timeZone,
    hourCycle: 'h23',
    year: 'numeric',
    month: 'numeric',
    day: 'numeric',
    hour: 'numeric',
    minute: 'numeric',
    second: 'numeric',
  }).formatToParts(instant)
  const part = (type: Intl.DateTimeFormatPartTypes) => Number(parts.find((p) => p.type === type)?.value)
  return Date.UTC(part('year'), part('month') - 1, part('day'), part('hour'), part('minute'), part('second'))
}

export function zoneOffsetMs(instant: number, timeZone: string | undefined): number {
  return wallClockAsUtc(instant, timeZone) - Math.floor(instant / 1000) * 1000
}

export function dayInZone(instant: Date, timeZone: string | undefined): string {
  const wall = new Date(wallClockAsUtc(instant.getTime(), timeZone))
  return `${wall.getUTCFullYear()}-${pad(wall.getUTCMonth() + 1)}-${pad(wall.getUTCDate())}`
}

export function addDays(day: string, days: number): string {
  const match = DAY.exec(day)
  if (!match) return day
  const shifted = new Date(Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]) + days))
  return `${shifted.getUTCFullYear()}-${pad(shifted.getUTCMonth() + 1)}-${pad(shifted.getUTCDate())}`
}

export function startOfDayInZone(day: string, timeZone: string | undefined): Date | null {
  const match = DAY.exec(day)
  if (!match) return null
  const wallMidnight = Date.UTC(Number(match[1]), Number(match[2]) - 1, Number(match[3]))
  if (Number.isNaN(wallMidnight)) return null
  const offsetAt = (at: number) => wallClockAsUtc(at, timeZone) - at
  let instant = wallMidnight
  for (let pass = 0; pass < 2; pass += 1) {
    instant = wallMidnight - offsetAt(instant)
  }
  if (dayInZone(new Date(instant), timeZone) !== day) {
    instant = wallMidnight - offsetAt(instant - SKIPPED_MIDNIGHT_LOOKBACK_MS)
  }
  return new Date(instant)
}
