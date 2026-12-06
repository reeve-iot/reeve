import { formatTimestamp, type TimestampOptions } from './formatDate'
import { useTimestamp } from './useTimestamp'

interface TimestampProps extends Omit<TimestampOptions, 'now'> {
  value: string | number | Date | null | undefined
  bare?: boolean
}

export function Timestamp({ value, bare = false, ...options }: TimestampProps) {
  const text = useTimestamp(value, options)
  const epochMs = value instanceof Date ? value.getTime() : value === null || value === undefined || value === '' ? Number.NaN : new Date(value).getTime()
  if (bare || Number.isNaN(epochMs)) return <>{text}</>
  const title = options.variant === 'precise' ? undefined : formatTimestamp(epochMs, { variant: 'precise', timeZone: options.timeZone })
  return <time dateTime={new Date(epochMs).toISOString()} title={title}>{text}</time>
}
