export interface GeofenceMapPerson {
  deviceId: string
  deviceLabel: string | null
  userId: string
  displayName: string
  latitude: number
  longitude: number
  accuracy: number | null
  recordedAtUtc: string | null
}

export function personMarkerCaption(person: GeofenceMapPerson): string {
  return person.deviceLabel ?? person.displayName
}
