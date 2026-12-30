export const UNKNOWN_DETECTION_LABEL = 'Unknown'

export type Detection = 'detected' | 'clear' | 'unknown' | 'undeclared'

export function detectionOf(readings: readonly (boolean | null)[], unavailable: boolean): Detection {
  if (readings.includes(true)) return 'detected'
  if (unavailable || readings.includes(null)) return 'unknown'
  return readings.length === 0 ? 'undeclared' : 'clear'
}
