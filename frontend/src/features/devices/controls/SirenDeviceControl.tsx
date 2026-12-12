import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Switch from '@mui/material/Switch'
import Tooltip from '@mui/material/Tooltip'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import Slider from '@mui/material/Slider'
import { useMutation } from '@tanstack/react-query'
import type { TypedSirenDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  toggleValue,
  textValue,
  isControllable,
  numberSetting,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import {
  CanonicalDeviceType,
  canonicalToggle,
  canonicalOpenEnum,
  canonicalNumber,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import { useServerSyncedState } from './useServerSyncedState'
import { formatNumber } from '../../../lib/formatNumber'

interface SirenDeviceControlProps {
  device: TypedSirenDevice
  canControl?: boolean
  compact?: boolean
}

const SirenCapabilityKeys = {
  isOn: 'siren.isOn',
  tone: 'siren.tone',
  volume: 'siren.volume',
  duration: 'siren.duration',
  strobe: 'siren.strobe',
} as const

function readSirenView(device: TypedSirenDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)

  const isOnEntry = getCapability(model, SirenCapabilityKeys.isOn)
  const toneEntry = getCapability(model, SirenCapabilityKeys.tone)
  const volumeEntry = getCapability(model, SirenCapabilityKeys.volume)
  const durationEntry = getCapability(model, SirenCapabilityKeys.duration)
  const strobeEntry = getCapability(model, SirenCapabilityKeys.strobe)

  const volumeSetting = numberSetting(volumeEntry, canControl, { min: 0, max: 100, unit: '' })
  const durationSetting = numberSetting(durationEntry, canControl, { min: 0, max: 86400, unit: '' })

  return {
    toneEntry,
    volumeEntry,
    durationEntry,
    strobeEntry,
    isOn: toggleValue(isOnEntry) ?? false,
    showTone: toneEntry !== undefined,
    tone: textValue(toneEntry),
    availableTones: toneEntry?.allowedTokens ?? null,
    showVolume: volumeEntry !== undefined,
    volume: volumeSetting.value,
    volumeMin: volumeSetting.min,
    volumeMax: volumeSetting.max,
    showDuration: durationEntry !== undefined,
    duration: durationSetting.value,
    durationMin: durationSetting.min,
    durationMax: durationSetting.max,
    showStrobe: strobeEntry !== undefined,
    strobe: toggleValue(strobeEntry) ?? false,
    canTogglePower: isControllable(canControl, isOnEntry),
    canChangeTone: isControllable(canControl, toneEntry),
    canChangeVolume: volumeSetting.can,
    canChangeDuration: durationSetting.can,
    canToggleStrobe: isControllable(canControl, strobeEntry),
  }
}

type SirenView = ReturnType<typeof readSirenView>

type SirenMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createSirenHandlers(view: SirenView, mutation: SirenMutation) {
  const { canTogglePower, canChangeTone, canChangeVolume, canChangeDuration, canToggleStrobe, isOn, strobe, durationMin, durationMax } = view
  return {
    handleTogglePower() {
      if (!canTogglePower) return
      mutation.mutate([canonicalToggle(SirenCapabilityKeys.isOn, !isOn)])
    },
    handleToneChange(value: string) {
      if (!canChangeTone) return
      mutation.mutate([canonicalOpenEnum(SirenCapabilityKeys.tone, value)])
    },
    handleVolumeCommit(_event: Event | React.SyntheticEvent, value: number | number[]) {
      if (!canChangeVolume) return
      const num = Array.isArray(value) ? value[0] : value
      mutation.mutate([canonicalNumber(SirenCapabilityKeys.volume, num)])
    },
    handleDurationChange(event: React.ChangeEvent<HTMLInputElement>) {
      if (!canChangeDuration) return
      const parsed = Number.parseInt(event.target.value, 10)
      if (!Number.isNaN(parsed) && parsed >= durationMin && parsed <= durationMax) {
        mutation.mutate([canonicalNumber(SirenCapabilityKeys.duration, parsed)])
      }
    },
    handleToggleStrobe() {
      if (!canToggleStrobe) return
      mutation.mutate([canonicalToggle(SirenCapabilityKeys.strobe, !strobe)])
    },
  }
}

function useSirenControl(device: TypedSirenDevice, canControl: boolean) {
  const { id: deviceId } = device

  const view = readSirenView(device, canControl)

  const [volumeDraft, setVolumeDraft] = useServerSyncedState(view.volume, view.volumeMin)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Siren, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  return {
    ...view,
    ...createSirenHandlers(view, canonicalCommandMutation),
    isCommandPending: canonicalCommandMutation.isPending,
    volumeDraft,
    setVolumeDraft,
  }
}

type SirenContext = ReturnType<typeof useSirenControl>

function renderCompact(c: SirenContext) {
  const { isOn } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Box sx={{ color: isOn ? 'error.main' : 'text.disabled', opacity: isOn ? 1 : 0.5, display: 'flex' }}>
        {getCategoryIcon('Siren', { fontSize: 'small' })}
      </Box>
      <Typography variant="body2" color={isOn ? 'errorText' : 'textDisabled'}>
        {isOn ? 'Active' : 'Inactive'}
      </Typography>
    </Box>
  )
}

function renderHeader(c: SirenContext) {
  const { canTogglePower, handleTogglePower, isCommandPending, isOn, tone } = c
  return (
    <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'center' }}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
        <Box
          sx={{
            width: 48,
            height: 48,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            borderRadius: '50%',
            bgcolor: isOn ? 'error.light' : 'action.disabledBackground',
            color: isOn ? 'error.main' : 'text.disabled',
            transition: 'all 0.3s ease',
          }}
        >
          {getCategoryIcon('Siren', { sx: { fontSize: '1.5rem' } })}
        </Box>
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600, color: isOn ? 'errorText.main' : 'text.primary' }}>
            {isOn ? 'Active' : 'Inactive'}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {tone || 'No tone set'}
          </Typography>
        </Box>
      </Stack>
      <Tooltip title={isOn ? 'Deactivate' : 'Activate'}>
        <Switch
          checked={isOn}
          onChange={handleTogglePower}
          disabled={!canTogglePower || isCommandPending}
          color="error"
          slotProps={{ input: { 'aria-label': isOn ? 'Deactivate' : 'Activate', role: 'switch' } }}
        />
      </Tooltip>
    </Stack>
  )
}

function renderTone(c: SirenContext) {
  const { availableTones, canChangeTone, handleToneChange, isCommandPending, showTone, tone, toneEntry } = c
  if (!(showTone && availableTones && availableTones.length > 0)) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
        {toneEntry?.label ?? 'Tone'}
      </Typography>
      <TextField
        select
        fullWidth
        size="small"
        value={tone ?? ''}
        onChange={(e) => handleToneChange(e.target.value)}
        disabled={!canChangeTone || isCommandPending}
        data-testid="tone-select"
      >
        <MenuItem value=""><em>None</em></MenuItem>
        {availableTones.map((t) => (
          <MenuItem key={t} value={t}>
            {formatOpenEnumLabel(t)}
          </MenuItem>
        ))}
      </TextField>
    </Box>
  )
}

function renderVolume(c: SirenContext) {
  const { canChangeVolume, handleVolumeCommit, isCommandPending, isOn, setVolumeDraft, showVolume, volume, volumeDraft, volumeEntry, volumeMax, volumeMin } = c
  if (!showVolume) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
        {volumeEntry?.label ?? 'Volume'}{volume !== null ? ` — ${formatNumber(volume, 'percent')}` : ''}
      </Typography>
      <Slider
        value={volumeDraft}
        min={volumeMin}
        max={volumeMax}
        onChange={(_, v) => setVolumeDraft(v as number)}
        onChangeCommitted={handleVolumeCommit}
        disabled={!canChangeVolume || isCommandPending}
        color={isOn ? 'error' : 'primary'}
        aria-label={volumeEntry?.label ?? 'Volume'}
        data-testid="volume-slider"
      />
    </Box>
  )
}

function renderDuration(c: SirenContext) {
  const { canChangeDuration, duration, durationEntry, durationMax, durationMin, handleDurationChange, isCommandPending, showDuration } = c
  if (!showDuration) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
        {durationEntry?.label ?? 'Duration'}
      </Typography>
      <TextField
        type="number"
        size="small"
        value={duration ?? ''}
        onChange={handleDurationChange}
        disabled={!canChangeDuration || isCommandPending}
        slotProps={{ htmlInput: { min: durationMin, max: durationMax, step: 1, 'aria-label': durationEntry?.label ?? 'Duration' } }}
        helperText={`seconds (${durationMin}–${durationMax})`}
        data-testid="duration-input"
      />
    </Box>
  )
}

function renderStrobe(c: SirenContext) {
  const { canToggleStrobe, handleToggleStrobe, isCommandPending, isOn, showStrobe, strobe, strobeEntry } = c
  if (!showStrobe) return null
  return (
    <Stack direction="row" sx={{ px: 1, justifyContent: 'space-between', alignItems: 'center' }}>
      <Typography variant="caption" sx={{ fontWeight: 600 }}>
        {strobeEntry?.label ?? 'Strobe'}
      </Typography>
      <Tooltip title={strobe ? 'Disable strobe' : 'Enable strobe'}>
        <Switch
          checked={Boolean(strobe)}
          onChange={handleToggleStrobe}
          disabled={!canToggleStrobe || isCommandPending}
          color={isOn ? 'error' : 'default'}
          slotProps={{ input: { 'aria-label': strobeEntry?.label ?? 'Strobe', role: 'switch' } }}
          data-testid="strobe-switch"
        />
      </Tooltip>
    </Stack>
  )
}

export function SirenDeviceControl({
  device,
  canControl = false,
  compact = false,
}: SirenDeviceControlProps) {
  const context = useSirenControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      {renderHeader(context)}

      {renderTone(context)}

      {renderVolume(context)}

      {renderDuration(context)}

      {renderStrobe(context)}
    </Stack>
  )
}
