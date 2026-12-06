export interface ScheduleSlot {
  hour: number
  minute: number
  temperature: number
}

export function parseScheduleString(s: string): ScheduleSlot[] {
  if (!s || !s.trim()) return []
  return s.trim().split(' ').map((part) => {
    const [time, tempRaw] = part.split('/')
    const [hourStr, minuteStr] = time.split(':')
    const hour = Number.parseInt(hourStr, 10)
    const minute = Number.parseInt(minuteStr, 10)
    const temperature = Number.parseFloat(tempRaw)
    return { hour, minute, temperature }
  })
}

export function serializeScheduleSlots(slots: ScheduleSlot[]): string {
  return slots
    .map((s) => `${String(s.hour).padStart(2, '0')}:${String(s.minute).padStart(2, '0')}/${s.temperature}°C`)
    .join(' ')
}
