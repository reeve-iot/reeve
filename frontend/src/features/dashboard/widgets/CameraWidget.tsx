import { useEffect, useRef, useState } from 'react'
import Hls from 'hls.js'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Typography from '@mui/material/Typography'
import FullscreenIcon from '@mui/icons-material/Fullscreen'
import PlayArrowOutlinedIcon from '@mui/icons-material/PlayArrowOutlined'
import VideocamOffIcon from '@mui/icons-material/VideocamOff'
import type { CameraEntry, CameraWidget as CameraWidgetType } from '../types'
import { useWatch } from '../../widget-sdk/react/useWatch'
import { CameraFullscreenOverlay } from './CameraFullscreenOverlay'
import { CameraPreview } from '../../devices/camera/CameraPreview'

interface CameraStreamProps {
  entry: CameraEntry
  startLive?: boolean
}

function CameraEmpty({ text }: { text: string }) {
  return (
    <Box
      sx={{
        height: '100%',
        display: 'flex',
        flexDirection: 'column',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'action.hover',
        borderRadius: 1,
        p: 2,
      }}
    >
      <VideocamOffIcon color="disabled" sx={{ fontSize: 40, mb: 1 }} />
      <Typography variant="caption" color="textSecondary">
        {text}
      </Typography>
    </Box>
  )
}

function LiveGate({ label, onShow }: { label: string; onShow: () => void }) {
  return (
    <Box
      data-testid="camera-widget-live-gate"
      sx={{
        height: '100%',
        display: 'flex',
        flexDirection: 'column',
        alignItems: 'center',
        justifyContent: 'center',
        gap: 1,
        bgcolor: 'grey.900',
        color: 'grey.400',
        borderRadius: 1,
        p: 2,
      }}
    >
      <VideocamOffIcon sx={{ fontSize: 40 }} />
      <Button
        size="small"
        variant="outlined"
        color="inherit"
        startIcon={<PlayArrowOutlinedIcon />}
        aria-label={`Show live view of ${label}`}
        onClick={(event) => {
          event.stopPropagation()
          onShow()
        }}
      >
        Show live
      </Button>
    </Box>
  )
}

function DeviceCameraStream({ entry }: { entry: CameraEntry }) {
  if (!entry.deviceId) return <CameraEmpty text="No camera device selected" />
  return <CameraPreview deviceId={entry.deviceId} label={entry.label || 'Camera'} />
}

function CameraStream({ entry, startLive = false }: CameraStreamProps) {
  const [live, setLive] = useState(false)
  const isDevice = entry.source === 'device'
  const configured = isDevice ? Boolean(entry.deviceId) : Boolean(entry.url)
  if (configured && !live && !startLive) return <LiveGate label={entry.label || 'Camera'} onShow={() => setLive(true)} />
  if (isDevice) return <DeviceCameraStream entry={entry} />
  return <UrlCameraStream entry={entry} />
}

function UrlCameraStream({ entry }: { entry: CameraEntry }) {
  const [error, setError] = useState(false)
  const [version, setVersion] = useState(0)
  const videoRef = useRef<HTMLVideoElement>(null)

  const [prevUrl, setPrevUrl] = useState(entry.url)
  const [prevStreamType, setPrevStreamType] = useState(entry.streamType)
  if (entry.url !== prevUrl || entry.streamType !== prevStreamType) {
    setPrevUrl(entry.url)
    setPrevStreamType(entry.streamType)
    setError(false)
    setVersion(0)
  }

  useEffect(() => {
    if (entry.streamType !== 'snapshot' || !entry.url || entry.refreshIntervalSeconds <= 0) return

    const interval = setInterval(() => {
      setVersion((v) => v + 1)
      setError(false)
    }, entry.refreshIntervalSeconds * 1000)

    return () => clearInterval(interval)
  }, [entry.url, entry.refreshIntervalSeconds, entry.streamType])

  useEffect(() => {
    if (entry.streamType !== 'hls' || !entry.url || error) return
    const video = videoRef.current
    if (!video) return

    if (Hls.isSupported()) {
      const hls = new Hls()
      hls.loadSource(entry.url)
      hls.attachMedia(video)
      hls.on(Hls.Events.ERROR, (_evt, data) => {
        if (data.fatal) setError(true)
      })
      return () => hls.destroy()
    }

    if (video.canPlayType('application/vnd.apple.mpegurl')) {
      video.src = entry.url
      return () => {
        video.src = ''
      }
    }

    setError(true)
  }, [entry.url, entry.streamType, error])

  const mediaSx = {
    width: '100%',
    height: '100%',
    objectFit: 'contain' as const,
    borderRadius: 1,
  }

  if (error || !entry.url) {
    return <CameraEmpty text={entry.url ? 'Camera stream failed' : 'No camera URL provided'} />
  }

  if (entry.streamType === 'mjpeg') {
    return (
      <Box
        component="img"
        src={entry.url}
        onError={() => setError(true)}
        sx={mediaSx}
        alt={entry.label || 'Camera stream'}
      />
    )
  }

  if (entry.streamType === 'hls') {
    return (
      <Box
        component="video"
        ref={videoRef}
        autoPlay
        muted
        playsInline
        onError={() => setError(true)}
        sx={mediaSx}
      />
    )
  }

  const imageUrl = entry.url.includes('?')
    ? `${entry.url}&v=${version}`
    : `${entry.url}?v=${version}`

  return (
    <Box
      component="img"
      src={imageUrl}
      onError={() => setError(true)}
      sx={mediaSx}
      alt={entry.label || 'Camera stream'}
    />
  )
}

function MotionBadge({ deviceId }: { deviceId: string }) {
  const motion = useWatch({ kind: 'cameraMotion', deviceId })
  if (motion.status !== 'ready' || !motion.value.active) return null
  return (
    <Chip
      label="Motion"
      size="small"
      color="warning"
      sx={{ position: 'absolute', top: 4, left: 4, zIndex: 1, fontWeight: 'bold' }}
    />
  )
}

interface CameraWidgetProps {
  widget: CameraWidgetType
}

export function CameraWidget({ widget }: CameraWidgetProps) {
  const [selectedCamera, setSelectedCamera] = useState<CameraEntry | null>(null)
  const cameras = widget.cameras ?? []
  const cols = widget.gridColumns ?? Math.max(1, Math.ceil(Math.sqrt(cameras.length)))

  if (cameras.length === 0) {
    return <CameraEmpty text="No cameras configured" />
  }

  return (
    <>
      <Box
        sx={{
          display: 'grid',
          gridTemplateColumns: `repeat(${cols}, 1fr)`,
          gap: 0.5,
          height: '100%',
          width: '100%',
        }}
      >
        {cameras.map((camera) => (
          <Box
            key={camera.id}
            sx={{ position: 'relative', cursor: 'pointer', overflow: 'hidden', borderRadius: 1 }}
            onClick={() => setSelectedCamera(camera)}
          >
            {selectedCamera?.id === camera.id ? (
              <CameraEmpty text="Showing full screen" />
            ) : (
              <CameraStream entry={camera} />
            )}
            {camera.deviceId && <MotionBadge deviceId={camera.deviceId} />}
            <Box
              sx={{
                position: 'absolute',
                bottom: 0,
                left: 0,
                right: 0,
                background: 'linear-gradient(transparent, rgba(0,0,0,0.6))',
                p: 0.5,
                display: 'flex',
                justifyContent: 'space-between',
                alignItems: 'center',
              }}
            >
              {/* eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes */}
              <Typography variant="caption" sx={{ color: 'white' }} noWrap>
                {camera.label}
              </Typography>
              {/* eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes */}
              <FullscreenIcon sx={{ fontSize: 16, color: 'white', opacity: 0.8 }} />
            </Box>
          </Box>
        ))}
      </Box>
      <CameraFullscreenOverlay
        open={!!selectedCamera}
        label={selectedCamera?.label ?? ''}
        onClose={() => setSelectedCamera(null)}
      >
        {selectedCamera && <CameraStream entry={selectedCamera} startLive />}
      </CameraFullscreenOverlay>
    </>
  )
}
