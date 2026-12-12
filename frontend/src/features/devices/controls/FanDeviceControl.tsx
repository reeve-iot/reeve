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
  toggleValue,
  textValue,
  formatCanonicalToken,
  isControllable,
  numberSetting,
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

function readFanView(device: TypedFanDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)

  const isOnEntry = getCapability(model, FanCapabilityKeys.isOn)
  const percentEntry = getCapability(model, FanCapabilityKeys.percent)
  const fanModeEntry = getCapability(model, FanCapabilityKeys.fanMode)
  const oscillatingEntry = getCapability(model, FanCapabilityKeys.oscillating)
  const presetModeEntry = getCapability(model, FanCapabilityKeys.presetMode)
  const directionEntry = getCapability(model, FanCapabilityKeys.direction)

  const percentSetting = numberSetting(percentEntry, canControl, { min: 0, max: 100, unit: '%' })

  return {
    fanModeEntry,
    percentEntry,
    presetModeEntry,
    directionEntry,
    isOn: toggleValue(isOnEntry) ?? false,
    showPercent: percentEntry !== undefined,
    percent: percentSetting.value,
    percentMin: percentSetting.min,
    percentMax: percentSetting.max,
    percentUnit: percentSetting.unit,
    fanMode: fanModeEntry?.value?.kind === CapabilityKind.Enum ? fanModeEntry.value.text : null,
    fanModes: fanModeEntry?.allowedTokens ?? [],
    showFanMode: fanModeEntry !== undefined,
    oscillating: toggleValue(oscillatingEntry),
    showOscillating: oscillatingEntry !== undefined,
    showPresetMode: presetModeEntry !== undefined,
    presetMode: textValue(presetModeEntry),
    availablePresets: presetModeEntry?.allowedTokens ?? null,
    showDirection: directionEntry !== undefined,
    direction: directionEntry?.value?.kind === CapabilityKind.Enum ? directionEntry.value.text : null,
    directionTokens: directionEntry?.allowedTokens ?? [],
    canTogglePower: isControllable(canControl, isOnEntry),
    canSetPercent: percentSetting.can,
    canChangeMode: isControllable(canControl, fanModeEntry),
    canOscillate: isControllable(canControl, oscillatingEntry),
    canPreset: isControllable(canControl, presetModeEntry),
    canDirection: isControllable(canControl, directionEntry),
  }
}

type FanView = ReturnType<typeof readFanView>

type FanMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createFanHandlers(view: FanView, mutation: FanMutation) {
  const { canTogglePower, canSetPercent, canChangeMode, canOscillate, canPreset, canDirection, isOn, oscillating } = view
  return {
    handleTogglePower() {
      if (!canTogglePower) return
      mutation.mutate([canonicalToggle(FanCapabilityKeys.isOn, !isOn)])
    },
    handlePercentCommit(_: Event | React.SyntheticEvent, value: number | number[]) {
      if (!canSetPercent) return
      mutation.mutate([canonicalNumber(FanCapabilityKeys.percent, value as number)])
    },
    handleModeChange(mode: string) {
      if (!canChangeMode) return
      mutation.mutate([canonicalEnum(FanCapabilityKeys.fanMode, mode)])
    },
    handleToggleOscillation() {
      if (!canOscillate) return
      mutation.mutate([canonicalToggle(FanCapabilityKeys.oscillating, !oscillating)])
    },
    handlePresetChange(value: string) {
      if (!canPreset) return
      mutation.mutate([canonicalOpenEnum(FanCapabilityKeys.presetMode, value)])
    },
    handleDirectionChange(value: string) {
      if (!canDirection) return
      mutation.mutate([canonicalEnum(FanCapabilityKeys.direction, value)])
    },
  }
}

function useFanControl(device: TypedFanDevice, canControl: boolean) {
  const { id: deviceId } = device

  const view = readFanView(device, canControl)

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

  const [percentValue, setPercentValue] = useServerSyncedState(view.percent, view.percentMin)

  return {
    ...view,
    ...createFanHandlers(view, canonicalCommandMutation),
    isCommandPending: canonicalCommandMutation.isPending,
    percentValue,
    setPercentValue,
  }
}

type FanContext = ReturnType<typeof useFanControl>

function renderCompact(c: FanContext) {
  const { fanMode, isOn } = c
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

function renderHeader(c: FanContext) {
  const { canTogglePower, fanMode, handleTogglePower, isCommandPending, isOn } = c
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
  )
}

function renderFanModes(c: FanContext) {
  const { canChangeMode, fanMode, fanModeEntry, fanModes, handleModeChange, isCommandPending, isOn, showFanMode } = c
  if (!showFanMode) return null
  return (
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
  )
}

function renderPercent(c: FanContext) {
  const { canSetPercent, handlePercentCommit, isCommandPending, isOn, percent, percentEntry, percentMax, percentMin, percentUnit, percentValue, setPercentValue, showPercent } = c
  if (!showPercent) return null
  return (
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
  )
}

function renderOscillating(c: FanContext) {
  const { canOscillate, handleToggleOscillation, isCommandPending, isOn, oscillating, showOscillating } = c
  if (!(showOscillating && oscillating !== null)) return null
  return (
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
  )
}

function renderPreset(c: FanContext) {
  const { availablePresets, canPreset, handlePresetChange, isCommandPending, isOn, presetMode, presetModeEntry, showPresetMode } = c
  if (!(showPresetMode && availablePresets && availablePresets.length > 0)) return null
  return (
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
  )
}

function renderDirection(c: FanContext) {
  const { canDirection, direction, directionEntry, directionTokens, handleDirectionChange, isCommandPending, isOn, showDirection } = c
  if (!(showDirection && directionTokens.length > 0)) return null
  return (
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
  )
}

function renderSpinStyle() {
  return (
    <style dangerouslySetInnerHTML={{ __html: `
        @keyframes spin {
          from { transform: rotate(0deg); }
          to { transform: rotate(360deg); }
        }
      `}} />
  )
}

export function FanDeviceControl({
  device,
  canControl = false,
  compact = false,
}: FanDeviceControlProps) {
  const context = useFanControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      {renderHeader(context)}

      {renderFanModes(context)}

      {renderPercent(context)}

      {renderOscillating(context)}

      {renderPreset(context)}

      {renderDirection(context)}

      {renderSpinStyle()}
    </Stack>
  )
}
