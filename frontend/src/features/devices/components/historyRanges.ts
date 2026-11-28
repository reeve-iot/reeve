export interface HistoryRangeOption {
  hours: number
  label: string
}

export const HISTORY_RANGE_OPTIONS: readonly HistoryRangeOption[] = [
  { hours: 1, label: 'Last hour' },
  { hours: 6, label: 'Last 6 hours' },
  { hours: 24, label: 'Last 24 hours' },
  { hours: 168, label: 'Last 7 days' },
  { hours: 720, label: 'Last 30 days' },
]

export const DEFAULT_HISTORY_RANGE_HOURS = 24

export function historyWindowPhrase(hours: number): string {
  const option = HISTORY_RANGE_OPTIONS.find((candidate) => candidate.hours === hours)
  if (option) return option.label.replace(/^Last /, 'last ')

  if (hours >= 48) return `last ${Math.round(hours / 24)} days`
  if (hours === 1) return 'last hour'
  return `last ${hours} hours`
}
