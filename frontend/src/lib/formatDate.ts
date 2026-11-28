export type TimestampVariant = 'auto' | 'absolute' | 'precise' | 'time' | 'timeSeconds' | 'trace' | 'day' | 'date'

export interface TimestampOptions {
  variant?: TimestampVariant
  fallback?: string
  now?: number
  timeZone?: string
}

const MINUTE_MS = 60_000
const DAY_MS = 24 * 60 * MINUTE_MS

const FORMATS = {
  absolute: { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' },
  absoluteWithYear: { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' },
  precise: { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' },
  time: { hour: '2-digit', minute: '2-digit' },
  timeSeconds: { hour: '2-digit', minute: '2-digit', second: '2-digit' },
  day: { month: 'short', day: 'numeric' },
  date: { year: 'numeric', month: 'short', day: 'numeric' },
  year: { year: 'numeric' },
  trace: { hour: '2-digit', minute: '2-digit', second: '2-digit', fractionalSecondDigits: 3 },
} satisfies Record<string, Intl.DateTimeFormatOptions>

const formatters = new Map<string, Intl.DateTimeFormat>()

function intlFormat(key: keyof typeof FORMATS, epochMs: number, timeZone?: string): string {
  const cacheKey = `${key}|${timeZone ?? ''}`
  let formatter = formatters.get(cacheKey)
  if (formatter === undefined) {
    formatter = new Intl.DateTimeFormat('en-US', { ...FORMATS[key], hourCycle: 'h23', timeZone })
    formatters.set(cacheKey, formatter)
  }
  return formatter.format(epochMs)
}

function relative(elapsedMs: number): string {
  const minutes = Math.floor(Math.max(0, elapsedMs) / MINUTE_MS)
  if (minutes < 1) return 'just now'
  if (minutes < 60) return `${minutes} min ago`
  return `${Math.floor(minutes / 60)} hr ago`
}

export function formatTimestamp(value: string | number | Date | null | undefined, options: TimestampOptions = {}): string {
  const { variant = 'auto', fallback = '—', now = Date.now(), timeZone } = options
  if (value === null || value === undefined || value === '') return fallback
  const epochMs = value instanceof Date ? value.getTime() : new Date(value).getTime()
  if (Number.isNaN(epochMs)) return fallback

  if (variant === 'auto' && now - epochMs < DAY_MS) return relative(now - epochMs)
  if (variant !== 'auto' && variant !== 'absolute') return intlFormat(variant, epochMs, timeZone)
  const sameYear = intlFormat('year', epochMs, timeZone) === intlFormat('year', now, timeZone)
  return intlFormat(sameYear ? 'absolute' : 'absoluteWithYear', epochMs, timeZone)
}
