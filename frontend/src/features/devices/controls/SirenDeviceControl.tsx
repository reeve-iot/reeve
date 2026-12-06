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
  numberValue,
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

export function SirenDeviceControl({
  device,
  canControl = false,
  compact = false,
}: SirenDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const isOnEntry = getCapability(model, SirenCapabilityKeys.isOn)
  const toneEntry = getCapability(model, SirenCapabilityKeys.tone)
  const volumeEntry = getCapability(model, SirenCapabilityKeys.volume)
  const durationEntry = getCapability(model, SirenCapabilityKeys.duration)
  const strobeEntry = getCapability(model, SirenCapabilityKeys.strobe)

  const isOn = toggleValue(isOnEntry) ?? false

  const showTone = toneEntry !== undefined
  const tone = textValue(toneEntry)
  const availableTones = toneEntry?.allowedTokens ?? null

  const showVolume = volumeEntry !== undefined
  const volume = numberValue(volumeEntry)
  const volumeMin = volumeEntry?.min ?? 0
  const volumeMax = volumeEntry?.max ?? 100
  const [volumeDraft, setVolumeDraft] = useServerSyncedState(volume, volumeMin)

  const showDuration = durationEntry !== undefined
  const duration = numberValue(durationEntry)
  const durationMin = durationEntry?.min ?? 0
  const durationMax = durationEntry?.max ?? 86400

  const showStrobe = strobeEntry !== undefined
  const strobe = toggleValue(strobeEntry) ?? false

  const canTogglePower = canControl && (isOnEntry?.controllable ?? true)
  const canChangeTone = canControl && (toneEntry?.controllable ?? true)
  const canChangeVolume = canControl && (volumeEntry?.controllable ?? true)
  const canChangeDuration = canControl && (durationEntry?.controllable ?? true)
  const canToggleStrobe = canControl && (strobeEntry?.controllable ?? true)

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

  const isCommandPending = canonicalCommandMutation.isPending

  const handleTogglePower = () => {
    if (!canTogglePower) return
    canonicalCommandMutation.mutate([canonicalToggle(SirenCapabilityKeys.isOn, !isOn)])
  }

  const handleToneChange = (value: string) => {
    if (!canChangeTone) return
    canonicalCommandMutation.mutate([canonicalOpenEnum(SirenCapabilityKeys.tone, value)])
  }

  const handleVolumeCommit = (_event: Event | React.SyntheticEvent, value: number | number[]) => {
    if (!canChangeVolume) return
    const num = Array.isArray(value) ? value[0] : value
    canonicalCommandMutation.mutate([canonicalNumber(SirenCapabilityKeys.volume, num)])
  }

  const handleDurationChange = (event: React.ChangeEvent<HTMLInputElement>) => {
    if (!canChangeDuration) return
    const parsed = Number.parseInt(event.target.value, 10)
    if (!Number.isNaN(parsed) && parsed >= durationMin && parsed <= durationMax) {
      canonicalCommandMutation.mutate([canonicalNumber(SirenCapabilityKeys.duration, parsed)])
    }
  }

  const handleToggleStrobe = () => {
    if (!canToggleStrobe) return
    canonicalCommandMutation.mutate([canonicalToggle(SirenCapabilityKeys.strobe, !strobe)])
  }

  if (compact) {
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

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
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
              {tone ? tone : 'No tone set'}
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

      {showTone && availableTones && availableTones.length > 0 && (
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
      )}

      {showVolume && (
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
      )}

      {showDuration && (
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
      )}

      {showStrobe && (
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
      )}
    </Stack>
  )
}
