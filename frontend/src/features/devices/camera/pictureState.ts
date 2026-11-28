import { transportOf } from './cameraDiagnostics'
import { hasNoPicture, type CameraMedia } from './useCameraMedia'

export type PictureState = 'connecting' | 'live' | 'failed'

export function pictureKeyOf(media: CameraMedia): string {
  const rung = transportOf(media)
  return rung === 'webrtc' || rung === 'fmp4' ? `${rung}:${media.streamGeneration}` : `still:${media.snapshotUrl}`
}

export function pictureStateOf(media: CameraMedia, settledKey: string | null): PictureState {
  if (media.kind === 'loading') return 'connecting'
  if (hasNoPicture(media)) return 'failed'
  return settledKey === pictureKeyOf(media) ? 'live' : 'connecting'
}
