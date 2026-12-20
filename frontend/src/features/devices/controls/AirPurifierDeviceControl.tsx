import React from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import FormControlLabel from '@mui/material/FormControlLabel'
import MenuItem from '@mui/material/MenuItem'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import { useMutation } from '@tanstack/react-query'
import type { TypedAirPurifierDevice } from '../../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  CapabilityKind,
  canonicalEnum,
  canonicalNumber,
  canonicalOpenEnum,
  canonicalToggle,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { formatNumber } from '../../../lib/formatNumber'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { getCategoryIcon } from '../deviceCategory'
import {
  buildCapabilityModel,
  formatCanonicalToken,
  getCapability,
  isControllable,
  numberSetting,
  numberValue,
  textValue,
  toggleValue,
  type CapabilityModelEntry,
} from './capabilityRendering'
import { CapabilityGroup } from './CapabilityGroup'
import { useCommandErrorMeta } from './commandErrorCopy'
import { capabilityLabel, getTreatment } from './sensorCapabilityTreatments'
import { useServerSyncedState } from './useServerSyncedState'

interface AirPurifierDeviceControlProps {
  device: TypedAirPurifierDevice
  canControl?: boolean
  compact?: boolean
}

const AirPurifierCapabilityKeys = {
  isOn: 'airpurifier.isOn',
  fanMode: 'airpurifier.fanMode',
  oscillating: 'airpurifier.oscillating',
  percent: 'airpurifier.percent',
  presetMode: 'airpurifier.presetMode',
  direction: 'airpurifier.direction',
  temperature: 'airpurifier.temperature',
  humidity: 'airpurifier.humidity',
  co2: 'airpurifier.co2',
  voc: 'airpurifier.voc',
  pm1: 'airpurifier.pm1',
  pm25: 'airpurifier.pm25',
  pm10: 'airpurifier.pm10',
  formaldehyde: 'airpurifier.formaldehyde',
  airQualityIndex: 'airpurifier.airQualityIndex',
  airQuality: 'airpurifier.airQuality',
  hepaFilterLife: 'airpurifier.hepaFilterLife',
  carbonFilterLife: 'airpurifier.carbonFilterLife',
  hepaFilterChange: 'airpurifier.hepaFilterChange',
  carbonFilterChange: 'airpurifier.carbonFilterChange',
  command: 'airpurifier.command',
} as const

const READING_KEYS = [
  AirPurifierCapabilityKeys.pm25,
  AirPurifierCapabilityKeys.pm10,
  AirPurifierCapabilityKeys.pm1,
  AirPurifierCapabilityKeys.co2,
  AirPurifierCapabilityKeys.voc,
  AirPurifierCapabilityKeys.formaldehyde,
  AirPurifierCapabilityKeys.airQualityIndex,
  AirPurifierCapabilityKeys.temperature,
  AirPurifierCapabilityKeys.humidity,
] as const

const RESET_HEPA_TOKEN = 'reset_hepa_filter'
const RESET_CARBON_TOKEN = 'reset_carbon_filter'

const FILTERS = [
  {
    name: 'HEPA filter',
    life: AirPurifierCapabilityKeys.hepaFilterLife,
    change: AirPurifierCapabilityKeys.hepaFilterChange,
    resetToken: RESET_HEPA_TOKEN,
  },
  {
    name: 'Carbon filter',
    life: AirPurifierCapabilityKeys.carbonFilterLife,
    change: AirPurifierCapabilityKeys.carbonFilterChange,
    resetToken: RESET_CARBON_TOKEN,
  },
] as const

const CHANGE_COLORS: Record<string, 'success' | 'warning' | 'error'> = {
  ok: 'success',
  warning: 'warning',
  critical: 'error',
}

function enumToken(entry: CapabilityModelEntry | undefined): string | null {
  return entry?.value?.kind === CapabilityKind.Enum ? entry.value.text : null
}

function readAirPurifierView(device: TypedAirPurifierDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)
  const entry = (key: string) => getCapability(model, key)

  const isOnEntry = entry(AirPurifierCapabilityKeys.isOn)
  const percentEntry = entry(AirPurifierCapabilityKeys.percent)
  const fanModeEntry = entry(AirPurifierCapabilityKeys.fanMode)
  const oscillatingEntry = entry(AirPurifierCapabilityKeys.oscillating)
  const presetModeEntry = entry(AirPurifierCapabilityKeys.presetMode)
  const directionEntry = entry(AirPurifierCapabilityKeys.direction)
  const airQualityEntry = entry(AirPurifierCapabilityKeys.airQuality)
  const commandEntry = entry(AirPurifierCapabilityKeys.command)
  const percentSetting = numberSetting(percentEntry, canControl, { min: 0, max: 100, unit: '%' })

  const commandTokens = commandEntry?.allowedTokens ?? []
  const canSendCommand = isControllable(canControl, commandEntry) && commandEntry !== undefined

  return {
    isOn: toggleValue(isOnEntry) ?? false,
    canTogglePower: isControllable(canControl, isOnEntry),
    airQualityEntry,
    commandEntry,
    airQuality: enumToken(airQualityEntry),
    fanModeEntry,
    fanMode: enumToken(fanModeEntry),
    fanModes: fanModeEntry?.allowedTokens ?? [],
    canChangeMode: isControllable(canControl, fanModeEntry),
    percentEntry,
    percent: percentSetting.value,
    percentMin: percentSetting.min,
    percentMax: percentSetting.max,
    percentUnit: percentSetting.unit,
    canSetPercent: percentSetting.can,
    oscillating: toggleValue(oscillatingEntry),
    canOscillate: isControllable(canControl, oscillatingEntry),
    presetModeEntry,
    presetMode: textValue(presetModeEntry),
    presets: presetModeEntry?.allowedTokens ?? [],
    canPreset: isControllable(canControl, presetModeEntry),
    directionEntry,
    direction: enumToken(directionEntry),
    directionTokens: directionEntry?.allowedTokens ?? [],
    canDirection: isControllable(canControl, directionEntry),
    readings: READING_KEYS.map(entry).filter(
      (reading): reading is CapabilityModelEntry => reading !== undefined,
    ),
    filters: FILTERS.map((filter) => ({
      ...filter,
      lifeEntry: entry(filter.life),
      changeEntry: entry(filter.change),
      declaresReset: commandTokens.includes(filter.resetToken),
      canReset: canSendCommand && commandTokens.includes(filter.resetToken),
    })).filter(
      (filter) => filter.lifeEntry !== undefined || filter.changeEntry !== undefined || filter.declaresReset,
    ),
  }
}

type AirPurifierView = ReturnType<typeof readAirPurifierView>

function useAirPurifierControl(device: TypedAirPurifierDevice, canControl: boolean) {
  const { id: deviceId } = device
  const view = readAirPurifierView(device, canControl)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const mutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.AirPurifier, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const [percentValue, setPercentValue] = useServerSyncedState(view.percent, view.percentMin)

  return {
    ...view,
    isCommandPending: mutation.isPending,
    percentValue,
    setPercentValue,
    togglePower: () => {
      if (view.canTogglePower) mutation.mutate([canonicalToggle(AirPurifierCapabilityKeys.isOn, !view.isOn)])
    },
    commitPercent: (_: Event | React.SyntheticEvent, value: number | number[]) => {
      if (view.canSetPercent) mutation.mutate([canonicalNumber(AirPurifierCapabilityKeys.percent, value as number)])
    },
    changeMode: (mode: string) => {
      if (view.canChangeMode) mutation.mutate([canonicalEnum(AirPurifierCapabilityKeys.fanMode, mode)])
    },
    toggleOscillation: () => {
      if (view.canOscillate) {
        mutation.mutate([canonicalToggle(AirPurifierCapabilityKeys.oscillating, !view.oscillating)])
      }
    },
    changePreset: (value: string) => {
      if (view.canPreset) mutation.mutate([canonicalOpenEnum(AirPurifierCapabilityKeys.presetMode, value)])
    },
    changeDirection: (value: string) => {
      if (view.canDirection) mutation.mutate([canonicalEnum(AirPurifierCapabilityKeys.direction, value)])
    },
    resetFilter: (token: string) => {
      mutation.mutate([canonicalEnum(AirPurifierCapabilityKeys.command, token)])
    },
  }
}

type AirPurifierContext = ReturnType<typeof useAirPurifierControl>

function statusText(c: Pick<AirPurifierView, 'isOn' | 'airQuality'>): string {
  const power = c.isOn ? 'On' : 'Off'
  return c.airQuality === null ? power : `${power} · ${formatCanonicalToken(c.airQuality)}`
}

function renderCompact(c: AirPurifierContext) {
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Box sx={{ color: c.isOn ? 'primary.main' : 'text.disabled', display: 'flex' }}>
        {getCategoryIcon('AirPurifier', { fontSize: 'small' })}
      </Box>
      <Typography variant="body2" color={c.isOn ? 'textPrimary' : 'textDisabled'}>
        {statusText(c)}
      </Typography>
    </Box>
  )
}

function renderHeader(c: AirPurifierContext) {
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
            bgcolor: c.isOn ? 'primary.light' : 'action.disabledBackground',
            color: c.isOn ? 'primary.main' : 'text.disabled',
            transition: 'all 0.3s ease',
          }}
        >
          {getCategoryIcon('AirPurifier', { sx: { fontSize: '1.5rem' } })}
        </Box>
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            {c.isOn ? 'Running' : 'Stopped'}
          </Typography>
          {c.airQualityEntry !== undefined && (
            <Typography variant="body2" color="textSecondary">
              {c.airQuality === null ? 'Air quality unknown' : `Air quality ${formatCanonicalToken(c.airQuality).toLowerCase()}`}
            </Typography>
          )}
        </Box>
      </Stack>
      <Tooltip title={c.isOn ? 'Turn off' : 'Turn on'}>
        <Switch
          checked={c.isOn}
          onChange={c.togglePower}
          disabled={!c.canTogglePower || c.isCommandPending}
          color="primary"
          slotProps={{ input: { 'aria-label': c.isOn ? 'Turn off' : 'Turn on', role: 'switch' } }}
        />
      </Tooltip>
    </Stack>
  )
}

function renderFanModes(c: AirPurifierContext) {
  if (c.fanModeEntry === undefined || c.fanModes.length === 0) return null
  return (
    <Box>
      <Typography variant="body2" sx={{ fontWeight: 600, mb: 1.5 }}>
        {c.fanModeEntry.label}
      </Typography>
      <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }} data-testid="airpurifier-mode-options">
        {c.fanModes.map((mode) => (
          <Chip
            key={mode}
            label={formatCanonicalToken(mode)}
            onClick={() => c.changeMode(mode)}
            color={c.fanMode === mode ? 'primary' : 'default'}
            variant={c.fanMode === mode ? 'filled' : 'outlined'}
            disabled={!c.canChangeMode || !c.isOn || c.isCommandPending}
          />
        ))}
      </Box>
    </Box>
  )
}

function renderPercent(c: AirPurifierContext) {
  if (c.percentEntry === undefined) return null
  return (
    <Box sx={{ px: 1 }} data-testid="airpurifier-percent">
      <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{c.percentEntry.label}</Typography>
        <Typography variant="body2" color="textSecondary" data-testid="airpurifier-percent-value">
          {c.percent === null ? '—' : formatNumber(c.percentValue, c.percentUnit)}
        </Typography>
      </Box>
      <Slider
        value={c.percentValue}
        onChange={(_, v) => c.setPercentValue(v as number)}
        onChangeCommitted={c.commitPercent}
        disabled={!c.canSetPercent || !c.isOn || c.isCommandPending}
        data-testid="airpurifier-percent-slider"
        min={c.percentMin}
        max={c.percentMax}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => `${formatNumber(v, c.percentUnit)}`}
        aria-label="Fan speed"
      />
    </Box>
  )
}

function renderOscillating(c: AirPurifierContext) {
  if (c.oscillating === null) return null
  return (
    <FormControlLabel
      control={
        <Checkbox
          checked={c.oscillating}
          onChange={c.toggleOscillation}
          disabled={!c.canOscillate || !c.isOn || c.isCommandPending}
        />
      }
      label={<Typography variant="body2">Oscillate</Typography>}
    />
  )
}

function renderPreset(c: AirPurifierContext) {
  if (c.presetModeEntry === undefined || c.presets.length === 0) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
        {c.presetModeEntry.label}
      </Typography>
      <TextField
        select
        fullWidth
        size="small"
        value={c.presetMode ?? ''}
        onChange={(e) => c.changePreset(e.target.value)}
        disabled={!c.canPreset || !c.isOn || c.isCommandPending}
      >
        <MenuItem value=""><em>None</em></MenuItem>
        {c.presets.map((preset) => (
          <MenuItem key={preset} value={preset}>
            {formatOpenEnumLabel(preset)}
          </MenuItem>
        ))}
      </TextField>
    </Box>
  )
}

function renderDirection(c: AirPurifierContext) {
  if (c.directionEntry === undefined || c.directionTokens.length === 0) return null
  return (
    <Box>
      <Typography variant="body2" sx={{ fontWeight: 600, mb: 1.5 }}>
        {c.directionEntry.label}
      </Typography>
      <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }} data-testid="airpurifier-direction-options">
        {c.directionTokens.map((token) => (
          <Chip
            key={token}
            label={formatCanonicalToken(token)}
            onClick={() => c.changeDirection(token)}
            color={c.direction === token ? 'primary' : 'default'}
            variant={c.direction === token ? 'filled' : 'outlined'}
            disabled={!c.canDirection || !c.isOn || c.isCommandPending}
          />
        ))}
      </Box>
    </Box>
  )
}

function renderReadings(c: AirPurifierContext) {
  if (c.readings.length === 0) return null
  return (
    <CapabilityGroup title="Readings" entries={c.readings}>
      {c.readings.map((reading) => (
        <Box key={reading.key} sx={{ display: 'flex', justifyContent: 'space-between' }}>
          <Typography variant="body2">{capabilityLabel(reading)}</Typography>
          <Typography variant="body2" color="textSecondary">
            {getTreatment(reading).format(reading) ?? '—'}
          </Typography>
        </Box>
      ))}
    </CapabilityGroup>
  )
}

function renderFilters(c: AirPurifierContext) {
  if (c.filters.length === 0) return null
  return (
    <CapabilityGroup
      title="Filters"
      entries={c.filters.flatMap((filter) => [filter.lifeEntry, filter.changeEntry, filter.declaresReset ? c.commandEntry : undefined])}
    >
      {c.filters.map((filter) => {
        const life = numberValue(filter.lifeEntry)
        const change = enumToken(filter.changeEntry)
        return (
          <Stack
            key={filter.name}
            direction="row"
            spacing={1}
            sx={{ alignItems: 'center', justifyContent: 'space-between' }}
          >
            <Box>
              <Typography variant="body2" sx={{ fontWeight: 600 }}>{filter.name}</Typography>
              <Typography variant="body2" color="textSecondary">
                {life === null || filter.lifeEntry === undefined
                  ? '—'
                  : `${formatNumber(life, filter.lifeEntry.unit)} left`}
              </Typography>
            </Box>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
              {change !== null && (
                <Chip
                  size="small"
                  label={change === 'ok' ? 'OK' : `${formatCanonicalToken(change)}: replace`}
                  color={CHANGE_COLORS[change] ?? 'default'}
                  variant="outlined"
                />
              )}
              {filter.canReset && (
                <Button
                  size="small"
                  variant="outlined"
                  onClick={() => c.resetFilter(filter.resetToken)}
                  disabled={c.isCommandPending}
                  aria-label={`Reset ${filter.name}`}
                >
                  Reset
                </Button>
              )}
            </Stack>
          </Stack>
        )
      })}
    </CapabilityGroup>
  )
}

export function AirPurifierDeviceControl({
  device,
  canControl = false,
  compact = false,
}: AirPurifierDeviceControlProps) {
  const context = useAirPurifierControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      {renderHeader(context)}
      {renderFanModes(context)}
      {renderPercent(context)}
      {renderOscillating(context)}
      {renderPreset(context)}
      {renderDirection(context)}
      {renderReadings(context)}
      {renderFilters(context)}
    </Stack>
  )
}
