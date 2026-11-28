import { useCallback, useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import IconButton from '@mui/material/IconButton'
import Popover from '@mui/material/Popover'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import VisibilityOffOutlinedIcon from '@mui/icons-material/VisibilityOffOutlined'
import VideocamOutlinedIcon from '@mui/icons-material/VideocamOutlined'
import PlayArrowOutlinedIcon from '@mui/icons-material/PlayArrowOutlined'
import MicNoneOutlinedIcon from '@mui/icons-material/MicNoneOutlined'
import MicOffOutlinedIcon from '@mui/icons-material/MicOffOutlined'
import VolumeUpOutlinedIcon from '@mui/icons-material/VolumeUpOutlined'
import VolumeOffOutlinedIcon from '@mui/icons-material/VolumeOffOutlined'
import { useMutation } from '@tanstack/react-query'
import type { TypedCameraDevice } from '../../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  CapabilityKind,
  canonicalNumber,
  canonicalToggle,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { dashboardItem, navigationGroups } from '../../layout/navConfig'
import { useViewMode } from '../../viewMode/useViewMode'
import { transportOf, type CameraDiagnostics } from '../camera/cameraDiagnostics'
import { CameraDiagnosticsStrip } from '../camera/CameraDiagnosticsStrip'
import { CameraPreviewFrame } from '../camera/CameraPreview'
import { hasNoPicture, useCameraMedia } from '../camera/useCameraMedia'
import { isDiagnosticCapability, isSettingCapability } from '../capabilityRole'
import { useDeviceCommandTarget } from '../commandTarget'
import { CameraCapabilityKeys, cameraSkipKeys } from './cameraCapabilities'
import { CameraPtzPad } from './CameraPtzPad'
import { CapabilityGroup } from './CapabilityGroup'
import {
  buildCapabilityModel,
  formatCapabilityValue,
  getCapability,
  toggleValue,
  type CapabilityModel,
  type CapabilityModelEntry,
} from './capabilityRendering'
import { useCommandErrorMeta } from './commandErrorCopy'
import { MuteVolumeRow, ToggleConfigControl } from './ConfigCapabilityControls'
import { DrawerSettings } from './DrawerSettings'
import { useDrawerPresentation } from './drawerPresentation'
import { CapabilityControl, GenericCapabilityControls } from './GenericCapabilityControls'

interface CameraDeviceControlProps {
  device: TypedCameraDevice
  canControl?: boolean
  compact?: boolean
  dimCommands?: boolean
  collapsiblePreview?: boolean
  liveOnDemand?: boolean
}

const overlayButtonSx = {
  // eslint-disable-next-line no-restricted-syntax -- ink on a fixed dark scrim over the picture, white in both schemes
  color: 'common.white',
  bgcolor: 'rgba(0,0,0,0.45)',
  '&:hover': { bgcolor: 'rgba(0,0,0,0.65)' },
} as const

const DIMMED_COMMANDS = { opacity: 0.5, pointerEvents: 'none' } as const

const SHUTTER_NOTICE = 'The privacy shutter is closed.'
const LIVESTREAM_PRIVACY_NOTICE = 'Livestream privacy is on.'

function hiddenReason(
  shutter: CapabilityModelEntry | undefined,
  livestreamPrivacy: CapabilityModelEntry | undefined,
): string | null {
  if (toggleValue(shutter) === true) return SHUTTER_NOTICE
  if (toggleValue(livestreamPrivacy) === true) return LIVESTREAM_PRIVACY_NOTICE
  return null
}

function stateRow(entry: CapabilityModelEntry | undefined): CapabilityModelEntry | undefined {
  return (entry?.controllable ?? false) ? undefined : entry
}

type CameraBadge = { key: string; label: string; color: 'warning' | 'error' | 'info'; filled: boolean }

interface CameraPictureProps {
  deviceId: string
  label: string
  badges: CameraBadge[]
  withNote: boolean
  withDiagnostics: boolean
  stillsOnly: boolean
  suppressed: string | null
}

function BadgeScrim({ badges }: { badges: CameraBadge[] }) {
  if (badges.length === 0) return null
  return (
    <Box
      sx={{
        position: 'absolute',
        bottom: 0,
        left: 0,
        right: 0,
        display: 'flex',
        flexWrap: 'wrap',
        gap: 0.5,
        p: 0.75,
        background: 'linear-gradient(transparent, rgba(0,0,0,0.65))',
        pointerEvents: 'none',
      }}
    >
      {badges.map((badge) => (
        <Chip
          key={badge.key}
          label={badge.label}
          size="small"
          color={badge.color}
          variant={badge.filled ? 'filled' : 'outlined'}
          sx={{ fontWeight: 700, bgcolor: badge.filled ? undefined : 'background.paper' }}
        />
      ))}
    </Box>
  )
}

function CameraLiveGate({
  name,
  badges,
  reason,
  onShow,
}: {
  name: string
  badges: CameraBadge[]
  reason: string | null
  onShow: () => void
}) {
  return (
    <Stack spacing={1} data-testid="camera-live-gate">
      <Box
        sx={{
          position: 'relative',
          aspectRatio: '16 / 9',
          width: '100%',
          borderRadius: 1,
          overflow: 'hidden',
          bgcolor: 'grey.900',
          color: 'grey.400',
          display: 'flex',
          flexDirection: 'column',
          alignItems: 'center',
          justifyContent: 'center',
          gap: 0.5,
        }}
      >
        <VideocamOutlinedIcon sx={{ fontSize: 40 }} />
        {reason !== null && <Typography variant="caption">{reason}</Typography>}
        <BadgeScrim badges={badges} />
      </Box>
      {reason === null && (
        <Button
          fullWidth
          variant="outlined"
          startIcon={<PlayArrowOutlinedIcon />}
          aria-label={`Show live view of ${name}`}
          onClick={onShow}
        >
          Show live
        </Button>
      )}
    </Stack>
  )
}

function panelModel(model: CapabilityModel | null, inDrawer: boolean): CapabilityModel | null {
  if (model === null) return null
  const kept: CapabilityModel = new Map()
  for (const [key, entry] of model) {
    const diagnostic = isDiagnosticCapability(entry.key)
    if (diagnostic && !(entry.controllable ?? true)) continue
    if (inDrawer && (diagnostic || isSettingCapability(entry.key))) continue
    kept.set(key, entry)
  }
  return kept
}

function CameraPicture({ deviceId, label, badges, withNote, withDiagnostics, stillsOnly, suppressed }: CameraPictureProps) {
  const asked = useCameraMedia(deviceId, { stillsOnly })
  const media = suppressed === null
    ? asked
    : { ...asked, kind: 'unavailable' as const, webRtcUrl: null, socketUrl: null, streamUrl: null, snapshotUrl: null, notice: suppressed }
  const [diagnostics, setDiagnostics] = useState<Partial<CameraDiagnostics>>({})
  const [infoAnchor, setInfoAnchor] = useState<HTMLElement | null>(null)
  const [soundFor, setSoundFor] = useState<string | null>(null)
  const onDiagnostics = useCallback(
    (patch: Partial<CameraDiagnostics>) => setDiagnostics((previous) => ({ ...previous, ...patch })),
    [],
  )

  const rung = transportOf(media)
  const shown = diagnostics.transport === rung ? diagnostics : rung ? { transport: rung } : {}

  const picture =
    media.kind === 'stream'
      ? `${rung}:${media.streamGeneration}:${media.socketUrl ?? ''}:${media.webRtcUrl ?? ''}`
      : 'none'
  const muted = soundFor !== picture

  if (picture === 'none' && (soundFor !== null || Object.keys(diagnostics).length > 0)) {
    setSoundFor(null)
    setDiagnostics({})
    setInfoAnchor(null)
  }

  const audible = typeof shown.audio === 'string' && shown.audio.length > 0
  const measured = Object.values(shown).some((value) => value !== undefined && value !== '')
  const diagnosable = withDiagnostics && measured

  return (
    <>
        <Box sx={{ position: 'relative', aspectRatio: '16 / 9', width: '100%' }}>
          <CameraPreviewFrame
            media={media}
            label={label}
            refreshMs={stillsOnly ? 0 : undefined}
            onDiagnostics={onDiagnostics}
            muted={muted}
          />
          {(audible || diagnosable) && (
            <Box sx={{ position: 'absolute', top: 4, right: 4, display: 'flex', gap: 0.5 }}>
              {diagnosable && (
                <IconButton
                  size="small"
                  aria-label="Connection details"
                  onClick={(event) => setInfoAnchor(event.currentTarget)}
                  sx={overlayButtonSx}
                >
                  <InfoOutlinedIcon fontSize="small" />
                </IconButton>
              )}
              {audible && (
                <IconButton
                  size="small"
                  aria-label={muted ? 'Turn sound on' : 'Turn sound off'}
                  onClick={() => setSoundFor(muted ? picture : null)}
                  sx={overlayButtonSx}
                >
                  {muted ? <VolumeOffOutlinedIcon fontSize="small" /> : <VolumeUpOutlinedIcon fontSize="small" />}
                </IconButton>
              )}
            </Box>
          )}
          <BadgeScrim badges={badges} />
        </Box>
      {diagnosable && (
        <Popover
          open={infoAnchor !== null}
          anchorEl={infoAnchor}
          onClose={() => setInfoAnchor(null)}
          anchorOrigin={{ vertical: 'bottom', horizontal: 'right' }}
          transformOrigin={{ vertical: 'top', horizontal: 'right' }}
        >
          <Box sx={{ p: 1.5, maxWidth: 360 }}>
            <CameraDiagnosticsStrip diagnostics={shown} />
          </Box>
        </Popover>
      )}
      {withNote && hasNoPicture(media) && (
        <Typography variant="caption" color="textSecondary" data-testid="camera-no-picture-note">
          Live video is unavailable. The settings below are the camera's last reported state.
        </Typography>
      )}
    </>
  )
}

export function CameraDeviceControl({
  device,
  canControl = false,
  compact = false,
  dimCommands = false,
  collapsiblePreview = false,
  liveOnDemand = false,
}: CameraDeviceControlProps) {
  const { id: deviceId } = device
  const [previewOpen, setPreviewOpen] = useState(false)
  const [previewFor, setPreviewFor] = useState(deviceId)
  if (previewFor !== deviceId) {
    setPreviewFor(deviceId)
    setPreviewOpen(false)
  }
  const inDrawer = useDrawerPresentation() !== null
  const onDemand = liveOnDemand || inDrawer
  const target = useDeviceCommandTarget()
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  const model = buildCapabilityModel(device)
  const shownModel = panelModel(model, inDrawer)

  const entry = (key: string) => getCapability(shownModel, key)
  const streamState = inDrawer ? undefined : getCapability(model, CameraCapabilityKeys.streamState)
  const motion = entry(CameraCapabilityKeys.motion)
  const privacyShutter = entry(CameraCapabilityKeys.privacyShutter)
  const recording = entry(CameraCapabilityKeys.recording)
  const pan = entry(CameraCapabilityKeys.pan)
  const tilt = entry(CameraCapabilityKeys.tilt)
  const zoom = entry(CameraCapabilityKeys.zoom)
  const livestreamPrivacy = entry(CameraCapabilityKeys.livestreamPrivacy)
  const microphoneMuted = entry(CameraCapabilityKeys.microphoneMuted)
  const microphoneVolume = entry(CameraCapabilityKeys.microphoneVolume)
  const speakerMuted = entry(CameraCapabilityKeys.speakerMuted)
  const speakerVolume = entry(CameraCapabilityKeys.speakerVolume)
  const statusLight = getCapability(model, CameraCapabilityKeys.statusLight)
  const chimeEnabled = getCapability(model, CameraCapabilityKeys.chimeEnabled)

  const commandErrorMeta = useCommandErrorMeta()
  const commandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      target.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Camera, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: target.invalidateKeyFor(deviceId) })
    },
  })
  const send = (values: DeviceCommandValue[], options?: { onError?: () => void }) =>
    commandMutation.mutate(values, options)

  const isMoving = toggleValue(getCapability(model, CameraCapabilityKeys.ptzMoving)) ?? false
  const streamStateToken = streamState?.value?.kind === CapabilityKind.Enum ? streamState.value.text : null

  const badges = [
    toggleValue(motion) === true ? { key: 'motion', label: motion?.label || 'Motion', color: 'warning' as const, filled: true } : null,
    toggleValue(recording) === true ? { key: 'recording', label: recording?.label || 'Recording', color: 'error' as const, filled: false } : null,
    toggleValue(privacyShutter) === true ? { key: 'shutter', label: 'Privacy shutter closed', color: 'warning' as const, filled: false } : null,
    isMoving && !inDrawer ? { key: 'moving', label: 'Moving', color: 'info' as const, filled: false } : null,
  ].filter((badge) => badge !== null)

  const livestreamPrivate = toggleValue(livestreamPrivacy) === true
  const picture = (
    <CameraPicture
      key={livestreamPrivate ? 'private' : 'live'}
      deviceId={target.logicalDeviceId ?? device.id}
      label={device.friendlyName}
      badges={badges}
      withNote={!compact && model !== null && model.size > 0}
      withDiagnostics={!compact && mode === 'advanced'}
      stillsOnly={compact}
      suppressed={compact
        ? hiddenReason(privacyShutter, livestreamPrivacy)
        : livestreamPrivate ? LIVESTREAM_PRIVACY_NOTICE : null}
    />
  )

  if (compact) {
    const collapsible = collapsiblePreview
    const showPicture = !collapsible || previewOpen
    const reason = hiddenReason(privacyShutter, livestreamPrivacy)
    const collapsedReason = reason ?? (device.availability.toLowerCase() === 'offline' ? 'The camera is offline.' : null)
    const privacyToggle = (inline: boolean) => (
      <ToggleConfigControl
        entry={livestreamPrivacy?.controllable ? livestreamPrivacy : undefined}
        canControl={canControl}
        onToggle={(current) => send([canonicalToggle(CameraCapabilityKeys.livestreamPrivacy, !current)])}
        fallbackLabel="Livestream privacy"
        inline={inline ? { icon: <VisibilityOffOutlinedIcon fontSize="small" /> } : undefined}
      />
    )
    const microphoneToggle = (inline: boolean) => (
      <ToggleConfigControl
        entry={microphoneMuted?.controllable ? microphoneMuted : undefined}
        canControl={canControl}
        onToggle={(current) => send([canonicalToggle(CameraCapabilityKeys.microphoneMuted, !current)])}
        fallbackLabel="Microphone muted"
        inline={inline ? { icon: <MicOffOutlinedIcon fontSize="small" /> } : undefined}
      />
    )
    return (
      <Stack spacing={1} data-testid="camera-device-control-compact">
        {collapsible && (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.75, flexWrap: 'wrap' }}>
            <VideocamOutlinedIcon fontSize="small" color="action" />
            {!previewOpen && collapsedReason !== null ? (
              <Typography variant="caption" color="textSecondary">{collapsedReason}</Typography>
            ) : (
              <Button
                size="small"
                sx={{ px: 0.5, minWidth: 0 }}
                aria-label={`${previewOpen ? 'Hide' : 'Show'} preview of ${device.friendlyName}`}
                onClick={() => setPreviewOpen(!previewOpen)}
              >
                {previewOpen ? 'Hide preview' : 'Show preview'}
              </Button>
            )}
            {!previewOpen && badges.filter((badge) => reason === null || badge.key !== 'shutter').map((badge) => (
              <Chip
                key={badge.key}
                label={badge.label}
                size="small"
                color={badge.color}
                variant={badge.filled ? 'filled' : 'outlined'}
                sx={{ fontWeight: 700 }}
              />
            ))}
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, ml: 'auto', ...(dimCommands ? DIMMED_COMMANDS : {}) }}>
              {privacyToggle(true)}
              {microphoneToggle(true)}
            </Box>
          </Box>
        )}
        {showPicture && picture}
        {!collapsible && (livestreamPrivacy?.controllable === true || microphoneMuted?.controllable === true) && (
          <Stack spacing={0.5} sx={dimCommands ? DIMMED_COMMANDS : undefined}>
            {privacyToggle(false)}
            {microphoneToggle(false)}
          </Stack>
        )}
      </Stack>
    )
  }

  const streamStateRow = stateRow(streamState)
  const statusChips = streamStateRow === undefined
    ? []
    : [{
        key: 'stream',
        label: `${streamStateRow.label}: ${formatCapabilityValue(streamStateRow)}`,
        color: streamStateToken === 'streaming' ? 'success' as const : streamStateToken === 'unavailable' ? 'error' as const : 'default' as const,
      }]

  const controllableAxis = (axis: typeof pan) => ((axis?.controllable ?? true) ? axis : undefined)
  const readOnlyAxis = (axis: typeof pan) => ((axis?.controllable ?? true) ? undefined : axis)
  const statusLightIsOff = statusLight !== undefined && toggleValue(statusLight) === false
  const chimeIsOff = chimeEnabled !== undefined && toggleValue(chimeEnabled) === false
  const prerequisiteReason = (key: string): string | null => {
    if (key === CameraCapabilityKeys.statusLightBrightness && statusLightIsOff) {
      return `Turn on ${statusLight?.label || 'the status light'} first`
    }
    if (key === CameraCapabilityKeys.chimeSound && chimeIsOff) return `Turn on ${chimeEnabled?.label || 'the chime'} first`
    return null
  }
  const foldedSettings = inDrawer && model !== null ? [...model.values()].filter((item) => isSettingCapability(item.key)) : []

  const gateReason = livestreamPrivate
    ? LIVESTREAM_PRIVACY_NOTICE
    : device.availability.toLowerCase() === 'offline' ? 'The camera is offline.' : null
  const livePicture = !onDemand ? picture : previewOpen ? (
    <Stack spacing={1}>
      {picture}
      <Button
        fullWidth
        size="small"
        aria-label={`Hide live view of ${device.friendlyName}`}
        onClick={() => setPreviewOpen(false)}
      >
        Hide live
      </Button>
    </Stack>
  ) : (
    <CameraLiveGate
      name={device.friendlyName}
      badges={badges}
      reason={gateReason}
      onShow={() => setPreviewOpen(true)}
    />
  )

  return (
    <Stack spacing={2.5} data-testid="camera-device-control">
      {livePicture}

      <Stack spacing={2.5} sx={dimCommands ? DIMMED_COMMANDS : undefined}>
        {statusChips.length > 0 && (
          <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap' }}>
            {statusChips.map((chip) => (
              <Chip
                key={chip.key}
                data-testid="camera-stream-state"
                label={chip.label}
                size="small"
                color={chip.color}
                variant="outlined"
                sx={{ fontWeight: 700 }}
              />
            ))}
          </Box>
        )}

        <CapabilityGroup title="Pan, tilt & zoom" entries={[pan, tilt, zoom, entry(CameraCapabilityKeys.ptzPreset)]}>
          <CameraPtzPad
            pan={controllableAxis(pan)}
            tilt={controllableAxis(tilt)}
            moving={isMoving}
            canControl={canControl}
            onCommit={send}
          />
          <CapabilityControl entry={readOnlyAxis(pan)} canControl={canControl} onSend={send} fallbackLabel="Pan" />
          <CapabilityControl entry={readOnlyAxis(tilt)} canControl={canControl} onSend={send} fallbackLabel="Tilt" />
          <CapabilityControl entry={zoom} canControl={canControl} onSend={send} fallbackLabel="Zoom" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.ptzPreset)} canControl={canControl} onSend={send} fallbackLabel="Preset" />
        </CapabilityGroup>

        <CapabilityGroup title="Privacy" entries={[livestreamPrivacy, entry(CameraCapabilityKeys.recordingPrivacy), privacyShutter]}>
          <CapabilityControl entry={livestreamPrivacy} canControl={canControl} onSend={send} fallbackLabel="Livestream privacy" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.recordingPrivacy)} canControl={canControl} onSend={send} fallbackLabel="Recording privacy" />
          <CapabilityControl entry={privacyShutter} canControl={canControl} onSend={send} fallbackLabel="Privacy shutter" trueLabel="Closed" falseLabel="Open" />
        </CapabilityGroup>

        <CapabilityGroup title="Recording" entries={[recording, entry(CameraCapabilityKeys.snapshotRecording)]}>
          <CapabilityControl entry={recording} canControl={canControl} onSend={send} fallbackLabel="Recording" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.snapshotRecording)} canControl={canControl} onSend={send} fallbackLabel="Snapshot recording" />
        </CapabilityGroup>

        <CapabilityGroup
          title="Image"
          entries={[
            entry(CameraCapabilityKeys.nightVision),
            entry(CameraCapabilityKeys.nightVisionIllumination),
            entry(CameraCapabilityKeys.hdrMode),
            entry(CameraCapabilityKeys.imageFlipHorizontal),
            entry(CameraCapabilityKeys.imageFlipVertical),
            entry(CameraCapabilityKeys.imageRotation),
            entry(CameraCapabilityKeys.frameRate),
          ]}
        >
          <CapabilityControl entry={entry(CameraCapabilityKeys.nightVision)} canControl={canControl} onSend={send} fallbackLabel="Night vision" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.nightVisionIllumination)} canControl={canControl} onSend={send} fallbackLabel="Night vision illumination" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.hdrMode)} canControl={canControl} onSend={send} fallbackLabel="HDR mode" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.imageFlipHorizontal)} canControl={canControl} onSend={send} fallbackLabel="Flip horizontal" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.imageFlipVertical)} canControl={canControl} onSend={send} fallbackLabel="Flip vertical" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.imageRotation)} canControl={canControl} onSend={send} fallbackLabel="Rotation" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.frameRate)} canControl={canControl} onSend={send} fallbackLabel="Frame rate" />
        </CapabilityGroup>

        <CapabilityGroup
          title="Audio"
          entries={[microphoneMuted, microphoneVolume, speakerMuted, speakerVolume, entry(CameraCapabilityKeys.microphoneAgc)]}
        >
          <MuteVolumeRow
            mutedEntry={microphoneMuted}
            volumeEntry={microphoneVolume}
            canControl={canControl}
            onToggleMute={(current) => send([canonicalToggle(CameraCapabilityKeys.microphoneMuted, !current)])}
            onVolumeCommit={(value) => send([canonicalNumber(CameraCapabilityKeys.microphoneVolume, value)])}
            icon={<MicNoneOutlinedIcon fontSize="small" />}
            mutedIcon={<MicOffOutlinedIcon fontSize="small" />}
            fallbackLabel="Microphone"
          />
          <MuteVolumeRow
            mutedEntry={speakerMuted}
            volumeEntry={speakerVolume}
            canControl={canControl}
            onToggleMute={(current) => send([canonicalToggle(CameraCapabilityKeys.speakerMuted, !current)])}
            onVolumeCommit={(value) => send([canonicalNumber(CameraCapabilityKeys.speakerVolume, value)])}
            icon={<VolumeUpOutlinedIcon fontSize="small" />}
            mutedIcon={<VolumeOffOutlinedIcon fontSize="small" />}
            fallbackLabel="Speaker"
          />
          <CapabilityControl entry={entry(CameraCapabilityKeys.microphoneAgc)} canControl={canControl} onSend={send} fallbackLabel="Microphone AGC" />
        </CapabilityGroup>

        <CapabilityGroup
          title="Detection"
          entries={[stateRow(motion), entry(CameraCapabilityKeys.motionDetection), entry(CameraCapabilityKeys.motionSensitivity)]}
        >
          <CapabilityControl entry={stateRow(motion)} canControl={canControl} onSend={send} fallbackLabel="Motion" trueLabel="Detected" falseLabel="Clear" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.motionDetection)} canControl={canControl} onSend={send} fallbackLabel="Motion detection" />
          <CapabilityControl entry={entry(CameraCapabilityKeys.motionSensitivity)} canControl={canControl} onSend={send} fallbackLabel="Motion sensitivity" />
        </CapabilityGroup>

        <CapabilityGroup title="Indicators" entries={[entry(CameraCapabilityKeys.statusLight), entry(CameraCapabilityKeys.statusLightBrightness)]}>
          <CapabilityControl entry={entry(CameraCapabilityKeys.statusLight)} canControl={canControl} onSend={send} fallbackLabel="Status light" />
          <CapabilityControl
            entry={entry(CameraCapabilityKeys.statusLightBrightness)}
            canControl={canControl}
            onSend={send}
            fallbackLabel="Status light brightness"
            disabledReason={prerequisiteReason(CameraCapabilityKeys.statusLightBrightness)}
          />
        </CapabilityGroup>

        <CapabilityGroup title="Chime" entries={[entry(CameraCapabilityKeys.chimeEnabled), entry(CameraCapabilityKeys.chimeSound)]}>
          <CapabilityControl entry={entry(CameraCapabilityKeys.chimeEnabled)} canControl={canControl} onSend={send} fallbackLabel="Chime" />
          <CapabilityControl
            entry={entry(CameraCapabilityKeys.chimeSound)}
            canControl={canControl}
            onSend={send}
            fallbackLabel="Chime sound"
            disabledReason={prerequisiteReason(CameraCapabilityKeys.chimeSound)}
          />
        </CapabilityGroup>

        <GenericCapabilityControls
          model={shownModel}
          skipKeys={cameraSkipKeys((key) => getCapability(model, key)?.controllable)}
          canControl={canControl}
          onSend={send}
        />

        <DrawerSettings count={foldedSettings.length}>
          {foldedSettings.map((setting) => (
            <CapabilityControl
              key={setting.key}
              entry={setting}
              canControl={canControl}
              onSend={send}
              fallbackLabel={setting.label || setting.key}
              disabledReason={prerequisiteReason(setting.key)}
            />
          ))}
        </DrawerSettings>
      </Stack>
    </Stack>
  )
}
