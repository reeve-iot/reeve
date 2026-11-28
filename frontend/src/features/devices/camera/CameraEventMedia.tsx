import { useState } from 'react'
import type { CameraNotificationMedia } from '../../../contracts/generated/automations'
import { eventMediaUrl } from './eventMediaUrl'

export function CameraEventMedia({ media }: { media: CameraNotificationMedia }) {
  const [failed, setFailed] = useState(false)

  if (failed) {
    return null
  }

  const url = eventMediaUrl(media)
  const style = { display: 'block', marginTop: 8, maxWidth: '100%', borderRadius: 4 } as const

  return media.kind === 'Clip' ? (
    <video
      data-testid="camera-event-clip"
      src={url}
      controls
      preload="metadata"
      style={{ ...style, maxHeight: 180 }}
      onError={() => setFailed(true)}
    />
  ) : (
    <img
      data-testid="camera-event-snapshot"
      src={url}
      alt="What the camera saw"
      style={{ ...style, maxHeight: 180 }}
      onError={() => setFailed(true)}
    />
  )
}
