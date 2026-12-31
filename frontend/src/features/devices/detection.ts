export const UNKNOWN_DETECTION_LABEL = 'Unknown'

export type Detection = 'detected' | 'clear' | 'unknown' | 'undeclared'

export function detectionOf(readings: readonly (boolean | null)[], unavailable: boolean): Detection {
  if (readings.includes(true)) return 'detected'
  if (unavailable || readings.includes(null)) return 'unknown'
  return readings.length === 0 ? 'undeclared' : 'clear'
}

const ALARM_STATE_KEYS: ReadonlySet<string> = new Set(['smokecodetector.alarmState', 'gasdetector.alarmState'])

export function isAlarmStateKey(key: string): boolean {
  return ALARM_STATE_KEYS.has(key)
}

export function isAbnormalAlarmState(token: string | null | undefined): boolean {
  return token != null && token !== '' && token !== 'normal'
}

export function isCriticalAlarmState(token: string | null | undefined): boolean {
  return token === 'critical'
}

export type Verdict = Detection | 'warning'

export function verdictOf(detection: Detection, alarmState: string | null): Verdict {
  if (isCriticalAlarmState(alarmState)) return 'detected'
  const quiet = detection === 'clear' || detection === 'undeclared'
  return quiet && isAbnormalAlarmState(alarmState) ? 'warning' : detection
}
