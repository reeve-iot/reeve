import { useCallback, useEffect, useRef, useState, type ReactNode, type Ref } from 'react'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Typography from '@mui/material/Typography'
import VideocamOffIcon from '@mui/icons-material/VideocamOff'
import { transportOf, type CameraDiagnostics } from './cameraDiagnostics'
import { hasNoPicture, useCameraMedia, type CameraMedia } from './useCameraMedia'
import { CameraSocketVideo } from './CameraSocketVideo'
import { CameraWebRtcVideo } from './CameraWebRtcVideo'
import { pictureKeyOf, pictureStateOf, type PictureState } from './pictureState'

export interface CameraPreviewProps {
  deviceId: string
  label: string
  refreshMs?: number
  muted?: boolean
  square?: boolean
  pictureRef?: Ref<HTMLElement>
  onPictureState?: (state: PictureState) => void
}

export interface CameraPreviewFrameProps {
  media: CameraMedia
  label: string
  refreshMs?: number
  onDiagnostics?: (patch: Partial<CameraDiagnostics>) => void
  muted?: boolean
  square?: boolean
  pictureRef?: Ref<HTMLElement>
  onPictureState?: (state: PictureState) => void
}

const mediaSx = (square: boolean) => ({
  width: '100%',
  height: '100%',
  objectFit: 'contain' as const,
  borderRadius: square ? 0 : 1,
  display: 'block',
})

function Empty({ text, square }: { text: string; square: boolean }) {
  return (
    <Box
      sx={{
        height: '100%',
        display: 'flex',
        flexDirection: 'column',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'action.hover',
        borderRadius: square ? 0 : 1,
        p: 2,
      }}
    >
      <VideocamOffIcon color="disabled" sx={{ fontSize: 40, mb: 1 }} />
      <Typography variant="caption" sx={{ textAlign: 'center', color: 'text.secondary' }}>
        {text}
      </Typography>
    </Box>
  )
}

const CONNECTING_TEXT = 'Connecting…'

function Spinner({ label, square }: { label: string; square: boolean }) {
  return (
    <Box
      sx={{
        height: '100%',
        width: '100%',
        display: 'flex',
        flexDirection: 'column',
        gap: 1,
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'action.hover',
        borderRadius: square ? 0 : 1,
      }}
    >
      <CircularProgress size={28} aria-label={`Connecting to ${label}`} />
      <Typography variant="caption" sx={{ color: 'text.secondary' }}>
        {CONNECTING_TEXT}
      </Typography>
    </Box>
  )
}

function LivePoster({ snapshotUrl, label, square }: { snapshotUrl: string | null; label: string; square: boolean }) {
  const [failedUrl, setFailedUrl] = useState<string | null>(null)
  const still = snapshotUrl !== null && failedUrl !== snapshotUrl ? snapshotUrl : null
  if (still === null) {
    return (
      <Box sx={{ position: 'absolute', inset: 0 }}>
        <Spinner label={label} square={square} />
      </Box>
    )
  }

  return (
    <Box sx={{ position: 'absolute', inset: 0, bgcolor: 'action.hover', borderRadius: square ? 0 : 1, overflow: 'hidden' }}>
      <Box
        component="img"
        src={still}
        alt=""
        data-testid="camera-poster"
        onError={() => setFailedUrl(still)}
        sx={mediaSx(square)}
      />
      <Box
        role="status"
        aria-label={`Connecting to ${label}`}
        sx={{
          position: 'absolute',
          top: '50%',
          left: '50%',
          transform: 'translate(-50%, -50%)',
          display: 'flex',
          alignItems: 'center',
          gap: 0.75,
          px: 1,
          py: 0.25,
          borderRadius: 1,
          // eslint-disable-next-line no-restricted-syntax -- ink on a fixed dark scrim over the picture, white in both schemes
          color: 'common.white',
          bgcolor: 'rgba(0,0,0,0.55)',
        }}
      >
        <CircularProgress size={12} color="inherit" aria-hidden />
        <Typography variant="caption">{CONNECTING_TEXT}</Typography>
      </Box>
    </Box>
  )
}

function LiveWithPoster({
  snapshotUrl,
  label,
  square,
  onPlaying,
  children,
}: {
  snapshotUrl: string | null
  label: string
  square: boolean
  onPlaying: () => void
  children: (onPlaying: () => void) => ReactNode
}) {
  const [played, setPlayed] = useState(false)
  const handlePlaying = useCallback(() => {
    setPlayed(true)
    onPlaying()
  }, [onPlaying])
  return (
    <>
      {children(handlePlaying)}
      {!played && <LivePoster snapshotUrl={snapshotUrl} label={label} square={square} />}
    </>
  )
}

function liveVideoOf({
  media,
  rung,
  muted,
  square,
  onDiagnostics,
}: {
  media: CameraMedia
  rung: ReturnType<typeof transportOf>
  muted: boolean
  square: boolean
  onDiagnostics: CameraPreviewFrameProps['onDiagnostics']
}): ((onPlaying: () => void) => ReactNode) | null {
  if (media.kind !== 'stream') return null

  const { webRtcUrl, socketUrl, streamGeneration } = media
  if (rung === 'webrtc' && webRtcUrl) {
    return (onPlaying) => (
      <CameraWebRtcVideo
        key={`webrtc:${streamGeneration}`}
        signalUrl={webRtcUrl}
        deadlineMs={media.webRtcDeadlineMs}
        onFailed={media.onWebRtcFailed}
        onPlaying={onPlaying}
        onDiagnostics={onDiagnostics}
        hasFallback={Boolean(socketUrl)}
        muted={muted}
        sx={mediaSx(square)}
      />
    )
  }

  if (rung === 'fmp4' && socketUrl) {
    return (onPlaying) => (
      <CameraSocketVideo
        key={streamGeneration}
        socketUrl={socketUrl}
        onFailed={media.onMediaError}
        onPlaying={onPlaying}
        onDiagnostics={onDiagnostics}
        muted={muted}
        sx={mediaSx(square)}
      />
    )
  }

  return null
}

function PolledStill({
  src,
  label,
  square,
  onLoad,
  onError,
}: {
  src: string
  label: string
  square: boolean
  onLoad: () => void
  onError: () => void
}) {
  const [settled, setSettled] = useState(false)
  return (
    <>
      <Box
        component="img"
        src={src}
        alt={label}
        onLoad={() => {
          setSettled(true)
          onLoad()
        }}
        onError={() => {
          setSettled(true)
          onError()
        }}
        sx={mediaSx(square)}
      />
      {!settled && (
        <Box sx={{ position: 'absolute', inset: 0 }}>
          <Spinner label={label} square={square} />
        </Box>
      )}
    </>
  )
}

export function CameraPreview({ deviceId, label, refreshMs, muted, square, pictureRef, onPictureState }: CameraPreviewProps) {
  const media = useCameraMedia(deviceId)
  return (
    <CameraPreviewFrame
      media={media}
      label={label}
      refreshMs={refreshMs}
      muted={muted}
      square={square}
      pictureRef={pictureRef}
      onPictureState={onPictureState}
    />
  )
}

export function CameraPreviewFrame({
  media,
  label,
  refreshMs = 1000,
  onDiagnostics,
  muted = true,
  square = false,
  pictureRef,
  onPictureState,
}: CameraPreviewFrameProps) {
  const [tick, setTick] = useState(0)
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null)
  const requestedAt = useRef(0)

  const requestNextFrame = useCallback(() => {
    if (refreshMs <= 0) return
    if (timer.current !== null) clearTimeout(timer.current)
    const remaining = Math.max(0, refreshMs - (Date.now() - requestedAt.current))
    timer.current = setTimeout(() => {
      timer.current = null
      requestedAt.current = Date.now()
      setTick((value) => value + 1)
    }, remaining)
  }, [refreshMs])

  const rung = transportOf(media)

  const polling = media.kind === 'snapshot' && media.snapshotUrl !== null
  useEffect(() => {
    if (!polling) return
    requestedAt.current = Date.now()
    return () => {
      if (timer.current !== null) clearTimeout(timer.current)
      timer.current = null
    }
  }, [polling])

  const liveKey = `${rung}:${media.streamGeneration}`
  const stillUrl = media.snapshotUrl
  const { onMediaPlaying } = media

  const [settledKey, setSettledKey] = useState<string | null>(null)
  const pictureKey = pictureKeyOf(media)
  const pictureState = pictureStateOf(media, settledKey)
  useEffect(() => {
    onPictureState?.(pictureState)
  }, [pictureState, onPictureState])

  const onPlaying = useCallback(() => {
    setSettledKey(pictureKey)
    onMediaPlaying()
  }, [pictureKey, onMediaPlaying])

  const { onMediaError, onStillLoaded } = media
  const onFrameLoad = useCallback(() => {
    setSettledKey(pictureKey)
    onStillLoaded()
    requestNextFrame()
  }, [pictureKey, onStillLoaded, requestNextFrame])

  const onFrameError = useCallback(() => {
    onMediaError()
    requestNextFrame()
  }, [onMediaError, requestNextFrame])

  if (media.kind === 'loading') {
    return <Spinner label={label} square={square} />
  }

  if (hasNoPicture(media)) {
    return <Empty text={media.notice ?? 'This camera is not available right now.'} square={square} />
  }

  const live = liveVideoOf({ media, rung, muted, square, onDiagnostics })

  const picture = live ? (
    <LiveWithPoster
      key={liveKey}
      snapshotUrl={media.snapshotUrl}
      label={label}
      square={square}
      onPlaying={onPlaying}
    >
      {live}
    </LiveWithPoster>
  ) : (
    <PolledStill
      key={stillUrl}
      src={`${media.snapshotUrl}${media.snapshotUrl?.includes('?') ? '&' : '?'}v=${tick}`}
      label={label}
      square={square}
      onLoad={onFrameLoad}
      onError={onFrameError}
    />
  )

  const stillBox = { position: 'relative', height: '100%', width: '100%' } as const
  const zoomable = (
    <Box ref={pictureRef} sx={pictureRef ? { ...stillBox, transformOrigin: '0 0' } : stillBox}>
      {picture}
    </Box>
  )

  if (!media.notice) return zoomable

  return (
    <Box sx={{ position: 'relative', height: '100%', width: '100%' }}>
      {zoomable}
      <Box
        sx={{
          position: 'absolute',
          top: 0,
          left: 0,
          right: 0,
          background: 'linear-gradient(rgba(0,0,0,0.65), transparent)',
          p: 0.75,
          pr: 9,
        }}
      >
        {/* eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes */}
        <Typography variant="caption" sx={{ color: 'common.white' }}>
          {media.notice}
        </Typography>
      </Box>
    </Box>
  )
}
