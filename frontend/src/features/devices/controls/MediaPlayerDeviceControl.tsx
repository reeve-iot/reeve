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
  isControllable,
  numberSetting,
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
import { ToggleConfigControl } from './ConfigCapabilityControls'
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
  isOn: 'mediaplayer.isOn',
} as const

function formatTime(seconds: number | null): string {
  if (seconds === null || !Number.isFinite(seconds)) return '—'
  const m = Math.floor(seconds / 60)
  const s = Math.floor(seconds % 60)
  return `${m}:${s < 10 ? '0' : ''}${s}`
}

type TransportToken = 'play' | 'pause' | 'stop' | 'next' | 'previous'

const PLAYING_STATES = new Set(['playing', 'buffering'])

function readMediaPlayerView(device: TypedMediaPlayerDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)

  const stateEntry = getCapability(model, MediaPlayerCapabilityKeys.state)
  const volumeEntry = getCapability(model, MediaPlayerCapabilityKeys.volume)
  const mutedEntry = getCapability(model, MediaPlayerCapabilityKeys.isMuted)
  const sourceEntry = getCapability(model, MediaPlayerCapabilityKeys.source)
  const soundModeEntry = getCapability(model, MediaPlayerCapabilityKeys.soundMode)
  const titleEntry = getCapability(model, MediaPlayerCapabilityKeys.mediaTitle)
  const artistEntry = getCapability(model, MediaPlayerCapabilityKeys.mediaArtist)
  const commandEntry = getCapability(model, MediaPlayerCapabilityKeys.command)
  const positionEntry = getCapability(model, MediaPlayerCapabilityKeys.position)
  const durationEntry = getCapability(model, MediaPlayerCapabilityKeys.duration)
  const powerEntry = getCapability(model, MediaPlayerCapabilityKeys.isOn)

  const state = stateEntry?.value?.kind === CapabilityKind.Enum ? (stateEntry.value.text ?? null) : null

  const volumeSetting = numberSetting(volumeEntry, canControl, { min: 0, max: 100, unit: '' })

  const position = numberValue(positionEntry)
  const duration = numberValue(durationEntry)
  const seekMax = positionEntry?.max ?? duration ?? null

  const mediaTitle = textValue(titleEntry)
  const mediaArtist = textValue(artistEntry)

  return {
    powerEntry,
    canPower: isControllable(canControl, powerEntry),
    volumeEntry,
    sourceEntry,
    soundModeEntry,
    positionEntry,
    state,
    isPlaying: state !== null && PLAYING_STATES.has(state),
    showVolume: volumeEntry !== undefined,
    volume: volumeSetting.value,
    volumeMin: volumeSetting.min,
    volumeMax: volumeSetting.max,
    position,
    duration,
    positionMin: positionEntry?.min ?? 0,
    seekMax,
    showPosition: positionEntry !== undefined && durationEntry !== undefined && seekMax !== null && seekMax > 0,
    canSeek: isControllable(canControl, positionEntry),
    showMuted: mutedEntry !== undefined,
    isMuted: toggleValue(mutedEntry) ?? false,
    showSource: sourceEntry !== undefined,
    source: textValue(sourceEntry),
    availableSources: sourceEntry?.allowedTokens ?? null,
    showSoundMode: soundModeEntry !== undefined,
    soundMode: textValue(soundModeEntry),
    availableSoundModes: soundModeEntry?.allowedTokens ?? null,
    nowPlaying: mediaTitle ? (mediaArtist ? `${mediaTitle} — ${mediaArtist}` : mediaTitle) : null,
    showTransport: commandEntry !== undefined,
    canTransport: isControllable(canControl, commandEntry),
    canChangeVolume: volumeSetting.can,
    canToggleMute: isControllable(canControl, mutedEntry),
    canChangeSource: isControllable(canControl, sourceEntry),
    canChangeSoundMode: isControllable(canControl, soundModeEntry),
  }
}

type MediaPlayerView = ReturnType<typeof readMediaPlayerView>

type MediaPlayerMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createMediaPlayerHandlers(
  view: MediaPlayerView,
  mutation: MediaPlayerMutation,
  setIsSeeking: (seeking: boolean) => void,
) {
  const { canTransport, canChangeVolume, canSeek, canToggleMute, canChangeSource, canChangeSoundMode, isPlaying, isMuted } = view
  const handleTransport = (token: TransportToken) => {
    if (!canTransport) return
    mutation.mutate([canonicalEnum(MediaPlayerCapabilityKeys.command, token)])
  }
  return {
    handleTransport,
    handlePlayPause: () => handleTransport(isPlaying ? 'pause' : 'play'),
    handleVolumeCommit(_event: Event | SyntheticEvent, value: number | number[]) {
      if (!canChangeVolume) return
      const num = Array.isArray(value) ? value[0] : value
      mutation.mutate([canonicalNumber(MediaPlayerCapabilityKeys.volume, num)])
    },
    handlePositionCommit(_event: Event | SyntheticEvent, value: number | number[]) {
      setIsSeeking(false)
      if (!canSeek) return
      const num = Array.isArray(value) ? value[0] : value
      mutation.mutate([canonicalNumber(MediaPlayerCapabilityKeys.position, num)])
    },
    handlePowerToggle(current: boolean) {
      mutation.mutate([canonicalToggle(MediaPlayerCapabilityKeys.isOn, !current)])
    },
    handleMuteToggle() {
      if (!canToggleMute) return
      mutation.mutate([canonicalToggle(MediaPlayerCapabilityKeys.isMuted, !isMuted)])
    },
    handleSourceChange(value: string) {
      if (!canChangeSource) return
      mutation.mutate([canonicalOpenEnum(MediaPlayerCapabilityKeys.source, value)])
    },
    handleSoundModeChange(value: string) {
      if (!canChangeSoundMode) return
      mutation.mutate([canonicalOpenEnum(MediaPlayerCapabilityKeys.soundMode, value)])
    },
  }
}

function useMediaPlayerControl(device: TypedMediaPlayerDevice, canControl: boolean) {
  const { id: deviceId } = device

  const view = readMediaPlayerView(device, canControl)

  const [volumeLocal, setVolumeLocal] = useServerSyncedState(view.volume, view.volumeMin)
  const [isSeeking, setIsSeeking] = useState(false)
  const [positionLocal, setPositionLocal] = useServerSyncedState(view.position, view.positionMin, isSeeking)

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

  return {
    ...view,
    ...createMediaPlayerHandlers(view, canonicalCommandMutation, setIsSeeking),
    isCommandPending: canonicalCommandMutation.isPending,
    volumeLocal,
    setVolumeLocal,
    setIsSeeking,
    positionLocal,
    setPositionLocal,
  }
}

type MediaPlayerContext = ReturnType<typeof useMediaPlayerControl>

interface TransportButtonSpec {
  title: string
  icon: React.ReactNode
  color: 'default' | 'primary'
  onClick: () => void
}

function renderTransportButton(c: MediaPlayerContext, { title, icon, color, onClick }: TransportButtonSpec) {
  const { canTransport, isCommandPending } = c
  return (
    <Tooltip title={title}>
      <span>
        <IconButton
          onClick={onClick}
          disabled={!canTransport || isCommandPending}
          aria-label={title}
          size="large"
          color={color}
        >
          {icon}
        </IconButton>
      </span>
    </Tooltip>
  )
}

function renderTransport(c: MediaPlayerContext) {
  const { showTransport, isPlaying, handleTransport, handlePlayPause } = c
  if (!showTransport) return null
  return (
    <Stack direction="row" spacing={1} sx={{ justifyContent: 'center', alignItems: 'center' }}>
      {renderTransportButton(c, { title: 'Previous', icon: <SkipPreviousIcon />, color: 'default', onClick: () => handleTransport('previous') })}
      {renderTransportButton(c, { title: isPlaying ? 'Pause' : 'Play', icon: isPlaying ? <PauseIcon /> : <PlayArrowIcon />, color: 'primary', onClick: handlePlayPause })}
      {renderTransportButton(c, { title: 'Stop', icon: <StopIcon />, color: 'default', onClick: () => handleTransport('stop') })}
      {renderTransportButton(c, { title: 'Next', icon: <SkipNextIcon />, color: 'default', onClick: () => handleTransport('next') })}
    </Stack>
  )
}

function renderCompact(c: MediaPlayerContext) {
  const { isPlaying, nowPlaying, state } = c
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

function renderNowPlaying(c: MediaPlayerContext) {
  const { isPlaying, nowPlaying, state } = c
  return (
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
  )
}

function renderPower(c: MediaPlayerContext) {
  const { canPower, handlePowerToggle, isCommandPending, powerEntry } = c
  return (
    <ToggleConfigControl
      entry={powerEntry}
      canControl={canPower && !isCommandPending}
      onToggle={handlePowerToggle}
      fallbackLabel="Power"
      testId="mediaplayer-power-switch"
    />
  )
}

function renderVolumeRow(c: MediaPlayerContext) {
  const { canChangeVolume, canToggleMute, handleMuteToggle, handleVolumeCommit, isCommandPending, isMuted, setVolumeLocal, showMuted, showVolume, volume, volumeEntry, volumeLocal, volumeMax, volumeMin } = c
  if (!(showVolume || showMuted)) return null
  return (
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
  )
}

function renderPosition(c: MediaPlayerContext) {
  const { canSeek, duration, handlePositionCommit, isCommandPending, position, positionEntry, positionLocal, positionMin, seekMax, setIsSeeking, setPositionLocal, showPosition } = c
  if (!showPosition) return null
  return (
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
  )
}

function renderSource(c: MediaPlayerContext) {
  const { availableSources, canChangeSource, handleSourceChange, isCommandPending, showSource, source, sourceEntry } = c
  if (!(showSource && availableSources && availableSources.length > 0)) return null
  return (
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
  )
}

function renderSoundMode(c: MediaPlayerContext) {
  const { availableSoundModes, canChangeSoundMode, handleSoundModeChange, isCommandPending, showSoundMode, soundMode, soundModeEntry } = c
  if (!(showSoundMode && availableSoundModes && availableSoundModes.length > 0)) return null
  return (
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
  )
}

export function MediaPlayerDeviceControl({
  device,
  canControl = false,
  compact = false,
}: MediaPlayerDeviceControlProps) {
  const context = useMediaPlayerControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      {renderPower(context)}

      {renderNowPlaying(context)}

      {renderTransport(context)}

      {renderVolumeRow(context)}

      {renderPosition(context)}

      {renderSource(context)}

      {renderSoundMode(context)}
    </Stack>
  )
}
