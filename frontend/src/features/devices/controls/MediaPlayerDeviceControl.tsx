import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Tooltip from '@mui/material/Tooltip'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import Slider from '@mui/material/Slider'
import IconButton from '@mui/material/IconButton'
import SkipPreviousIcon from '@mui/icons-material/SkipPrevious'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import PauseIcon from '@mui/icons-material/Pause'
import StopIcon from '@mui/icons-material/Stop'
import SkipNextIcon from '@mui/icons-material/SkipNext'
import VolumeUpIcon from '@mui/icons-material/VolumeUp'
import VolumeOffIcon from '@mui/icons-material/VolumeOff'
import { useMutation } from '@tanstack/react-query'
import { useState, type SyntheticEvent } from 'react'
import type { TypedMediaPlayerDevice } from '../../../contracts/typedDeviceContracts'
import { useServerSyncedState } from './useServerSyncedState'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  toggleValue,
  textValue,
  numberValue,
  formatCanonicalToken,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalToggle,
  canonicalEnum,
  canonicalOpenEnum,
  canonicalNumber,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import { formatNumber } from '../../../lib/formatNumber'

interface MediaPlayerDeviceControlProps {
  device: TypedMediaPlayerDevice
  canControl?: boolean
  compact?: boolean
}

const MediaPlayerCapabilityKeys = {
  state: 'mediaplayer.state',
  volume: 'mediaplayer.volume',
  isMuted: 'mediaplayer.isMuted',
  source: 'mediaplayer.source',
  soundMode: 'mediaplayer.soundMode',
  mediaTitle: 'mediaplayer.mediaTitle',
  mediaArtist: 'mediaplayer.mediaArtist',
  command: 'mediaplayer.command',
  position: 'mediaplayer.position',
  duration: 'mediaplayer.duration',
} as const

function formatTime(seconds: number | null): string {
  if (seconds === null || !Number.isFinite(seconds)) return '—'
  const m = Math.floor(seconds / 60)
  const s = Math.floor(seconds % 60)
  return `${m}:${s < 10 ? '0' : ''}${s}`
}

type TransportToken = 'play' | 'pause' | 'stop' | 'next' | 'previous'

const PLAYING_STATES = new Set(['playing', 'buffering'])

export function MediaPlayerDeviceControl({
  device,
  canControl = false,
  compact = false,
}: MediaPlayerDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const stateEntry = getCapability(model, MediaPlayerCapabilityKeys.state)
  const volumeEntry = getCapability(model, MediaPlayerCapabilityKeys.volume)
  const mutedEntry = getCapability(model, MediaPlayerCapabilityKeys.isMuted)
  const sourceEntry = getCapability(model, MediaPlayerCapabilityKeys.source)
  const soundModeEntry = getCapability(model, MediaPlayerCapabilityKeys.soundMode)
  const titleEntry = getCapability(model, MediaPlayerCapabilityKeys.mediaTitle)
  const artistEntry = getCapability(model, MediaPlayerCapabilityKeys.mediaArtist)
  const commandEntry = getCapability(model, MediaPlayerCapabilityKeys.command)

  const state = stateEntry?.value?.kind === CapabilityKind.Enum ? (stateEntry.value.text ?? null) : null
  const isPlaying = state !== null && PLAYING_STATES.has(state)

  const showVolume = volumeEntry !== undefined
  const volume = numberValue(volumeEntry)
  const volumeMin = volumeEntry?.min ?? 0
  const volumeMax = volumeEntry?.max ?? 100
  const [volumeLocal, setVolumeLocal] = useServerSyncedState(volume, volumeMin)

  const positionEntry = getCapability(model, MediaPlayerCapabilityKeys.position)
  const durationEntry = getCapability(model, MediaPlayerCapabilityKeys.duration)
  const position = numberValue(positionEntry)
  const duration = numberValue(durationEntry)
  const positionMin = positionEntry?.min ?? 0
  const seekMax = positionEntry?.max ?? duration ?? null
  const showPosition =
    positionEntry !== undefined && durationEntry !== undefined && seekMax !== null && seekMax > 0
  const [isSeeking, setIsSeeking] = useState(false)
  const [positionLocal, setPositionLocal] = useServerSyncedState(position, positionMin, isSeeking)
  const canSeek = canControl && (positionEntry?.controllable ?? true)

  const showMuted = mutedEntry !== undefined
  const isMuted = toggleValue(mutedEntry) ?? false

  const showSource = sourceEntry !== undefined
  const source = textValue(sourceEntry)
  const availableSources = sourceEntry?.allowedTokens ?? null
  const showSoundMode = soundModeEntry !== undefined
  const soundMode = textValue(soundModeEntry)
  const availableSoundModes = soundModeEntry?.allowedTokens ?? null

  const mediaTitle = textValue(titleEntry)
  const mediaArtist = textValue(artistEntry)

  const showTransport = commandEntry !== undefined

  const canTransport = canControl && (commandEntry?.controllable ?? true)
  const canChangeVolume = canControl && (volumeEntry?.controllable ?? true)
  const canToggleMute = canControl && (mutedEntry?.controllable ?? true)
  const canChangeSource = canControl && (sourceEntry?.controllable ?? true)
  const canChangeSoundMode = canControl && (soundModeEntry?.controllable ?? true)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.MediaPlayer, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const isCommandPending = canonicalCommandMutation.isPending

  const handleTransport = (token: TransportToken) => {
    if (!canTransport) return
    canonicalCommandMutation.mutate([canonicalEnum(MediaPlayerCapabilityKeys.command, token)])
  }

  const handlePlayPause = () => handleTransport(isPlaying ? 'pause' : 'play')

  const handleVolumeCommit = (_event: Event | SyntheticEvent, value: number | number[]) => {
    if (!canChangeVolume) return
    const num = Array.isArray(value) ? value[0] : value
    canonicalCommandMutation.mutate([canonicalNumber(MediaPlayerCapabilityKeys.volume, num)])
  }

  const handlePositionCommit = (_event: Event | SyntheticEvent, value: number | number[]) => {
    setIsSeeking(false)
    if (!canSeek) return
    const num = Array.isArray(value) ? value[0] : value
    canonicalCommandMutation.mutate([canonicalNumber(MediaPlayerCapabilityKeys.position, num)])
  }

  const handleMuteToggle = () => {
    if (!canToggleMute) return
    canonicalCommandMutation.mutate([canonicalToggle(MediaPlayerCapabilityKeys.isMuted, !isMuted)])
  }

  const handleSourceChange = (value: string) => {
    if (!canChangeSource) return
    canonicalCommandMutation.mutate([canonicalOpenEnum(MediaPlayerCapabilityKeys.source, value)])
  }

  const handleSoundModeChange = (value: string) => {
    if (!canChangeSoundMode) return
    canonicalCommandMutation.mutate([canonicalOpenEnum(MediaPlayerCapabilityKeys.soundMode, value)])
  }

  const nowPlaying = mediaTitle
    ? mediaArtist
      ? `${mediaTitle} — ${mediaArtist}`
      : mediaTitle
    : null

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box sx={{ opacity: isPlaying ? 1 : 0.4, display: 'flex', alignItems: 'center', color: isPlaying ? 'primary.main' : 'text.disabled' }}>
          {getCategoryIcon('MediaPlayer', { fontSize: 'small' })}
        </Box>
        <Typography variant="body2" color={isPlaying ? 'primary' : 'textSecondary'} noWrap>
          {nowPlaying ?? (state ? formatCanonicalToken(state) : 'Idle')}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
        <Box
          sx={{
            width: 48,
            height: 48,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            borderRadius: '50%',
            bgcolor: isPlaying ? 'primary.light' : 'action.disabledBackground',
            color: isPlaying ? 'primary.main' : 'text.disabled',
            transition: 'all 0.3s ease',
          }}
        >
          {getCategoryIcon('MediaPlayer', { fontSize: 'medium' })}
        </Box>
        <Box sx={{ minWidth: 0 }}>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }} noWrap>
            {nowPlaying ?? 'Nothing playing'}
          </Typography>
          {state !== null && (
            <Typography variant="body2" color="textSecondary" data-testid="media-state">
              {formatCanonicalToken(state)}
            </Typography>
          )}
        </Box>
      </Stack>

      {showTransport && (
        <Stack direction="row" spacing={1} sx={{ justifyContent: 'center', alignItems: 'center' }}>
          <Tooltip title="Previous">
            <span>
              <IconButton
                onClick={() => handleTransport('previous')}
                disabled={!canTransport || isCommandPending}
                aria-label="Previous"
                size="large"
                color="default"
              >
                <SkipPreviousIcon />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title={isPlaying ? 'Pause' : 'Play'}>
            <span>
              <IconButton
                onClick={handlePlayPause}
                disabled={!canTransport || isCommandPending}
                aria-label={isPlaying ? 'Pause' : 'Play'}
                size="large"
                color="primary"
              >
                {isPlaying ? <PauseIcon /> : <PlayArrowIcon />}
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Stop">
            <span>
              <IconButton
                onClick={() => handleTransport('stop')}
                disabled={!canTransport || isCommandPending}
                aria-label="Stop"
                size="large"
                color="default"
              >
                <StopIcon />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Next">
            <span>
              <IconButton
                onClick={() => handleTransport('next')}
                disabled={!canTransport || isCommandPending}
                aria-label="Next"
                size="large"
                color="default"
              >
                <SkipNextIcon />
              </IconButton>
            </span>
          </Tooltip>
        </Stack>
      )}

      {(showVolume || showMuted) && (
        <Stack direction="row" spacing={2} sx={{ alignItems: 'center', px: 1 }}>
          {showMuted && (
            <Tooltip title={isMuted ? 'Unmute' : 'Mute'}>
              <span>
                <IconButton
                  onClick={handleMuteToggle}
                  disabled={!canToggleMute || isCommandPending}
                  aria-label={isMuted ? 'Unmute' : 'Mute'}
                  data-testid="mute-toggle"
                >
                  {isMuted ? <VolumeOffIcon /> : <VolumeUpIcon />}
                </IconButton>
              </span>
            </Tooltip>
          )}
          {showVolume && (
            <Box sx={{ flex: 1 }}>
              <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
                {volumeEntry?.label ?? 'Volume'}{volume !== null ? ` — ${formatNumber(volumeLocal, 'percent')}` : ''}
              </Typography>
              <Slider
                value={volumeLocal}
                min={volumeMin}
                max={volumeMax}
                onChange={(_, v) => setVolumeLocal(Array.isArray(v) ? v[0] : v)}
                onChangeCommitted={handleVolumeCommit}
                disabled={!canChangeVolume || isCommandPending}
                aria-label={volumeEntry?.label ?? 'Volume'}
                data-testid="volume-slider"
              />
            </Box>
          )}
        </Stack>
      )}

      {showPosition && (
        <Box sx={{ px: 1 }}>
          <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
            {`${formatTime(position === null ? null : positionLocal)} / ${formatTime(duration)}`}
          </Typography>
          <Slider
            value={positionLocal}
            min={positionMin}
            max={seekMax ?? 0}
            onChange={(_, v) => { setIsSeeking(true); setPositionLocal(Array.isArray(v) ? v[0] : v) }}
            onChangeCommitted={handlePositionCommit}
            disabled={!canSeek || isCommandPending}
            aria-label={positionEntry?.label ?? 'Position'}
            data-testid="position-slider"
          />
        </Box>
      )}

      {showSource && availableSources && availableSources.length > 0 && (
        <Box sx={{ px: 1 }}>
          <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
            {sourceEntry?.label ?? 'Source'}
          </Typography>
          <TextField
            select
            fullWidth
            size="small"
            value={source ?? ''}
            onChange={(e) => handleSourceChange(e.target.value)}
            disabled={!canChangeSource || isCommandPending}
            data-testid="source-select"
          >
            <MenuItem value=""><em>None</em></MenuItem>
            {availableSources.map((s) => (
              <MenuItem key={s} value={s}>
                {formatOpenEnumLabel(s)}
              </MenuItem>
            ))}
          </TextField>
        </Box>
      )}

      {showSoundMode && availableSoundModes && availableSoundModes.length > 0 && (
        <Box sx={{ px: 1 }}>
          <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
            {soundModeEntry?.label ?? 'Sound mode'}
          </Typography>
          <TextField
            select
            fullWidth
            size="small"
            value={soundMode ?? ''}
            onChange={(e) => handleSoundModeChange(e.target.value)}
            disabled={!canChangeSoundMode || isCommandPending}
            data-testid="sound-mode-select"
          >
            <MenuItem value=""><em>None</em></MenuItem>
            {availableSoundModes.map((m) => (
              <MenuItem key={m} value={m}>
                {formatOpenEnumLabel(m)}
              </MenuItem>
            ))}
          </TextField>
        </Box>
      )}
    </Stack>
  )
}
