import { useCallback, useEffect, useRef, useState } from 'react'
import Box from '@mui/material/Box'
import { useParams, useSearchParams } from 'react-router-dom'
import { CameraPreview } from './CameraPreview'
import { FullPageMessage } from '../../ui/States'
import { usePictureZoom } from './usePictureZoom'
import type { PictureState } from './pictureState'

export interface ReeveEmbedApi {
  setZoomable: (on: boolean) => void
  pictureState: () => PictureState
}

const hostWantsZoom = () => window.reeveEmbedZoomable === true

declare global {
  interface Window {
    reeveEmbed?: ReeveEmbedApi
    reeveEmbedZoomable?: boolean
  }
}

export function CameraEmbedPage() {
  const { deviceId } = useParams<{ deviceId: string }>()
  const [search] = useSearchParams()
  const withAudio = search.get('audio') === '1'
  const [zoomable, setZoomable] = useState(hostWantsZoom)
  const { frameRef, pictureRef } = usePictureZoom(zoomable)
  const pictureState = useRef<PictureState>('connecting')
  const onPictureState = useCallback((state: PictureState) => {
    pictureState.current = state
  }, [])

  useEffect(() => {
    const api: ReeveEmbedApi = { setZoomable: (on) => setZoomable(on === true), pictureState: () => pictureState.current }
    window.reeveEmbed = api
    api.setZoomable(hostWantsZoom())
    return () => {
      delete window.reeveEmbed
    }
  }, [])

  if (!deviceId) {
    return <FullPageMessage title="No camera" description="This address does not name a camera." />
  }

  return (
    <Box
      ref={frameRef}
      data-theme="dark"
      sx={{
        height: '100dvh',
        width: '100%',
        bgcolor: 'common.black',
        color: 'text.primary',
        overflow: 'hidden',
      }}
    >
      <CameraPreview deviceId={deviceId} label="the camera" muted={!withAudio} square pictureRef={pictureRef} onPictureState={onPictureState} />
    </Box>
  )
}
