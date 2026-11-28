import React from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Switch from '@mui/material/Switch'
import Slider from '@mui/material/Slider'
import Chip from '@mui/material/Chip'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import Tooltip from '@mui/material/Tooltip'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import { useMutation } from '@tanstack/react-query'
import type { TypedFanDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
  toggleValue,
  textValue,
  formatCanonicalToken,
  formatCanonicalUnit,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { useServerSyncedState } from './useServerSyncedState'
import { formatNumber } from '../../../lib/formatNumber'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalToggle,
  canonicalEnum,
  canonicalNumber,
  canonicalOpenEnum,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'

interface FanDeviceControlProps {
  device: TypedFanDevice
  canControl?: boolean
  compact?: boolean
}

const FanCapabilityKeys = {
  isOn: 'fan.isOn',
  percent: 'fan.percent',
  fanMode: 'fan.fanMode',
  oscillating: 'fan.oscillating',
  presetMode: 'fan.presetMode',
  direction: 'fan.direction',
} as const

export function FanDeviceControl({
  device,
  canControl = false,
  compact = false,
}: FanDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const isOnEntry = getCapability(model, FanCapabilityKeys.isOn)
  const percentEntry = getCapability(model, FanCapabilityKeys.percent)
  const fanModeEntry = getCapability(model, FanCapabilityKeys.fanMode)
  const oscillatingEntry = getCapability(model, FanCapabilityKeys.oscillating)
  const presetModeEntry = getCapability(model, FanCapabilityKeys.presetMode)
  const directionEntry = getCapability(model, FanCapabilityKeys.direction)

  const isOn = toggleValue(isOnEntry) ?? false

  const showPercent = percentEntry !== undefined
  const percent = numberValue(percentEntry)
  const percentMin = percentEntry?.min ?? 0
  const percentMax = percentEntry?.max ?? 100
  const percentUnit = formatCanonicalUnit(percentEntry?.unit) || '%'

  const fanMode = fanModeEntry?.value?.kind === CapabilityKind.Enum ? fanModeEntry.value.text : null
  const fanModes = fanModeEntry?.allowedTokens ?? []
  const showFanMode = fanModeEntry !== undefined

  const oscillating = toggleValue(oscillatingEntry)
  const showOscillating = oscillatingEntry !== undefined

  const showPresetMode = presetModeEntry !== undefined
  const presetMode = textValue(presetModeEntry)
  const availablePresets = presetModeEntry?.allowedTokens ?? null

  const showDirection = directionEntry !== undefined
  const direction = directionEntry?.value?.kind === CapabilityKind.Enum ? directionEntry.value.text : null
  const directionTokens = directionEntry?.allowedTokens ?? []

  const canTogglePower = canControl && (isOnEntry?.controllable ?? true)
  const canSetPercent = canControl && (percentEntry?.controllable ?? true)
  const canChangeMode = canControl && (fanModeEntry?.controllable ?? true)
  const canOscillate = canControl && (oscillatingEntry?.controllable ?? true)
  const canPreset = canControl && (presetModeEntry?.controllable ?? true)
  const canDirection = canControl && (directionEntry?.controllable ?? true)


  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Fan, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const isCommandPending = canonicalCommandMutation.isPending

  const [percentValue, setPercentValue] = useServerSyncedState(percent, percentMin)

  const handleTogglePower = () => {
    if (!canTogglePower) return
    canonicalCommandMutation.mutate([canonicalToggle(FanCapabilityKeys.isOn, !isOn)])
  }

  const handlePercentCommit = (_: Event | React.SyntheticEvent, value: number | number[]) => {
    if (!canSetPercent) return
    canonicalCommandMutation.mutate([canonicalNumber(FanCapabilityKeys.percent, value as number)])
  }

  const handleModeChange = (mode: string) => {
    if (!canChangeMode) return
    canonicalCommandMutation.mutate([canonicalEnum(FanCapabilityKeys.fanMode, mode)])
  }

  const handleToggleOscillation = () => {
    if (!canOscillate) return
    canonicalCommandMutation.mutate([canonicalToggle(FanCapabilityKeys.oscillating, !oscillating)])
  }

  const handlePresetChange = (value: string) => {
    if (!canPreset) return
    canonicalCommandMutation.mutate([canonicalOpenEnum(FanCapabilityKeys.presetMode, value)])
  }

  const handleDirectionChange = (value: string) => {
    if (!canDirection) return
    canonicalCommandMutation.mutate([canonicalEnum(FanCapabilityKeys.direction, value)])
  }

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box
          sx={{
            color: isOn ? 'primary.main' : 'text.disabled',
            opacity: isOn ? 1 : 0.5,
            display: 'flex',
            animation: isOn ? 'spin 2s linear infinite' : 'none',
          }}
        >
          {getCategoryIcon('Fan', { fontSize: 'small' })}
        </Box>
        <Typography variant="body2" color={isOn ? 'textPrimary' : 'textDisabled'}>
          {isOn ? (fanMode ? formatCanonicalToken(fanMode) : 'On') : 'Off'}
        </Typography>
        <style dangerouslySetInnerHTML={{ __html: `
          @keyframes spin {
            from { transform: rotate(0deg); }
            to { transform: rotate(360deg); }
          }
        `}} />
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
              bgcolor: isOn ? 'primary.light' : 'action.disabledBackground',
              color: isOn ? 'primary.main' : 'text.disabled',
              animation: isOn ? 'spin 2s linear infinite' : 'none',
              transition: 'all 0.3s ease'
            }}
          >
            {getCategoryIcon('Fan', { sx: { fontSize: '1.5rem' } })}
          </Box>
          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
              {isOn ? 'Running' : 'Stopped'}
            </Typography>
            <Typography variant="body2" color="textSecondary">
              {fanMode ? formatCanonicalToken(fanMode) : 'No mode set'}
            </Typography>
          </Box>
        </Stack>
        <Tooltip title={isOn ? 'Turn off' : 'Turn on'}>
          <Switch
            checked={isOn}
            onChange={handleTogglePower}
            disabled={!canTogglePower || isCommandPending}
            color="primary"
            slotProps={{ input: { 'aria-label': isOn ? 'Turn off' : 'Turn on', role: 'switch' } }}
          />
        </Tooltip>
      </Stack>

      {showFanMode && (
        <Box>
          <Typography variant="body2" sx={{ fontWeight: 600, mb: 1.5 }}>
            {fanModeEntry?.label ?? 'Fan mode'}
          </Typography>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }} data-testid="fan-mode-options">
            {fanModes.length > 0 ? (
              fanModes.map((mode) => {
                const isSelected = fanMode === mode
                const isDisabled = !canChangeMode || !isOn || isCommandPending
                return (
                  <Chip
                    key={mode}
                    label={formatCanonicalToken(mode)}
                    onClick={() => handleModeChange(mode)}
                    color={isSelected ? 'primary' : 'default'}
                    variant={isSelected ? 'filled' : 'outlined'}
                    disabled={isDisabled}
                    sx={isSelected && isDisabled ? {
                      '&.Mui-disabled': {
                        opacity: 1,
                        backgroundColor: 'primary.main',
                        color: 'primary.contrastText',
                      },
                    } : undefined}
                  />
                )
              })
            ) : (
              <Typography variant="caption" color="textSecondary" sx={{ fontStyle: 'italic' }}>
                No modes available
              </Typography>
            )}
          </Box>
        </Box>
      )}

      {showPercent && (
        <Box sx={{ px: 1 }} data-testid="fan-percent">
          <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>{percentEntry?.label ?? 'Speed'}</Typography>
            <Typography variant="body2" color="textSecondary" data-testid="fan-percent-value">{percent === null ? '—' : formatNumber(percentValue, percentUnit)}</Typography>
          </Box>
          <Slider
            value={percentValue}
            onChange={(_, v) => setPercentValue(v as number)}
            onChangeCommitted={handlePercentCommit}
            disabled={!canSetPercent || !isOn || isCommandPending}
            data-testid="fan-percent-slider"
            data-can-control={String(canSetPercent)}
            min={percentMin}
            max={percentMax}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => `${formatNumber(v, percentUnit)}`}
            aria-label="Fan speed"
          />
        </Box>
      )}

      {showOscillating && oscillating !== null && (
        <FormControlLabel
          control={
            <Checkbox
              checked={oscillating}
              onChange={handleToggleOscillation}
              disabled={!canOscillate || !isOn || isCommandPending}
            />
          }
          label={
            <Typography variant="body2">Oscillate</Typography>
          }
        />
      )}

      {showPresetMode && availablePresets && availablePresets.length > 0 && (
        <Box sx={{ px: 1 }}>
          <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
            {presetModeEntry?.label ?? 'Preset'}
          </Typography>
          <TextField
            select
            fullWidth
            size="small"
            value={presetMode ?? ''}
            onChange={(e) => handlePresetChange(e.target.value)}
            disabled={!canPreset || !isOn || isCommandPending}
          >
            <MenuItem value=""><em>None</em></MenuItem>
            {availablePresets.map((preset) => (
              <MenuItem key={preset} value={preset}>
                {formatOpenEnumLabel(preset)}
              </MenuItem>
            ))}
          </TextField>
        </Box>
      )}

      {showDirection && directionTokens.length > 0 && (
        <Box>
          <Typography variant="body2" sx={{ fontWeight: 600, mb: 1.5 }}>
            {directionEntry?.label ?? 'Direction'}
          </Typography>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }} data-testid="fan-direction-options">
            {directionTokens.map((token) => (
              <Chip
                key={token}
                label={formatCanonicalToken(token)}
                onClick={() => handleDirectionChange(token)}
                color={direction === token ? 'primary' : 'default'}
                variant={direction === token ? 'filled' : 'outlined'}
                disabled={!canDirection || !isOn || isCommandPending}
              />
            ))}
          </Box>
        </Box>
      )}

      <style dangerouslySetInnerHTML={{ __html: `
        @keyframes spin {
          from { transform: rotate(0deg); }
          to { transform: rotate(360deg); }
        }
      `}} />
    </Stack>
  )
}
