export type Detection = 'detected' | 'clear' | 'unknown'

export function detectionOf(readings: readonly (boolean | null)[], unavailable: boolean): Detection {
  if (readings.includes(true)) return 'detected'
  if (unavailable || readings.length === 0 || readings.includes(null)) return 'unknown'
  return 'clear'
}
