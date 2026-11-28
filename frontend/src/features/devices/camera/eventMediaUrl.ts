import type { CameraNotificationMedia } from '../../../contracts/generated/automations'

export function eventMediaUrl(media: CameraNotificationMedia): string {
  const base = `/api/devices/${media.deviceId}/camera/events/${encodeURIComponent(media.eventId)}`
  return media.kind === 'Clip' ? `${base}/clip.mp4` : `${base}/snapshot.jpg`
}
