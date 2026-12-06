import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import ButtonGroup from '@mui/material/ButtonGroup'
import Button from '@mui/material/Button'
import Divider from '@mui/material/Divider'
import Switch from '@mui/material/Switch'
import Slider from '@mui/material/Slider'
import InputAdornment from '@mui/material/InputAdornment'
import IconButton from '@mui/material/IconButton'
import Tooltip from '@mui/material/Tooltip'
import { useColorScheme } from '@mui/material/styles'
import { tokens } from '../../../lib/brandTokens'
import { useMutation } from '@tanstack/react-query'
import type { TypedClimateDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { useCallback, useState } from 'react'
import { ClimateScheduleEditor } from './ClimateScheduleEditor'
import { useServerSyncedState } from './useServerSyncedState'
import { parseScheduleString, serializeScheduleSlots } from './climateScheduleUtils'
import type { ScheduleSlot } from './climateScheduleUtils'
import { CircularSlider } from './CircularSlider'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
  toggleValue,
  textValue,
  formatCanonicalToken,
  formatCanonicalUnit,
  type CapabilityModelEntry,
} from './capabilityRendering'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalEnum,
  canonicalNumber,
  canonicalText,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'

import WhatshotIcon from '@mui/icons-material/Whatshot'
import PowerSettingsNewIcon from '@mui/icons-material/PowerSettingsNew'
import AcUnitIcon from '@mui/icons-material/AcUnit'
import ThermostatAutoIcon from '@mui/icons-material/ThermostatAuto'
import WaterDropIcon from '@mui/icons-material/WaterDrop'
import AirIcon from '@mui/icons-material/Air'

import CalendarMonthIcon from '@mui/icons-material/CalendarMonth'
import PanToolAltIcon from '@mui/icons-material/PanToolAlt'
import FlashOnIcon from '@mui/icons-material/FlashOn'
import SentimentSatisfiedAltIcon from '@mui/icons-material/SentimentSatisfiedAlt'
import NatureIcon from '@mui/icons-material/Nature'
import FlightTakeoffIcon from '@mui/icons-material/FlightTakeoff'
import WidgetsIcon from '@mui/icons-material/Widgets'

import ChildCareIcon from '@mui/icons-material/ChildCare'
import BatteryStdIcon from '@mui/icons-material/BatteryStd'
import LockIcon from '@mui/icons-material/Lock'
import WindowIcon from '@mui/icons-material/Window'
import EditIcon from '@mui/icons-material/Edit'
import CheckIcon from '@mui/icons-material/Check'
import CloseIcon from '@mui/icons-material/Close'
import AddIcon from '@mui/icons-material/Add'
import RemoveIcon from '@mui/icons-material/Remove'
import { useCommandErrorMeta } from './commandErrorCopy'
import { DrawerSettings } from './DrawerSettings'
import { useDrawerPresentation } from './drawerPresentation'
import { formatNumber } from '../../../lib/formatNumber'
import { OFF_LABEL } from '../basic/deviceStateWords'
import { DecimalField } from '../../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'

function withUnit(value: number, unit: string | null | undefined, fallback: string): string {
  const symbol = formatCanonicalUnit(unit) || fallback
  return formatNumber(value, symbol)
}

const OFF_MODES = new Set(['system_off', 'off'])

interface ClimateStateFacts {
  mode: string | null
  runningState: string | null
  current: number | null
  target: number | null
  heatingSetpoint: number | null
  coolingSetpoint: number | null
}

function climateStateLine({ mode, runningState, current, target, heatingSetpoint, coolingSetpoint }: ClimateStateFacts): string {
  const temperature = (value: number) => formatNumber(value, 'celsius')
  const setpointFor = (kind: 'heat' | 'cool' | 'either'): number | null =>
    (kind === 'heat' ? heatingSetpoint : kind === 'cool' ? coolingSetpoint : null) ?? target

  let head: string | null = null
  let setpoint: number | null = null
  let toSetpoint = false
  if (mode !== null && OFF_MODES.has(mode)) {
    head = OFF_LABEL
    setpoint = setpointFor('either')
  } else if (runningState !== null && runningState !== '') {
    switch (runningState) {
      case 'heat': head = 'Heating'; setpoint = setpointFor('heat'); toSetpoint = true; break
      case 'cool': head = 'Cooling'; setpoint = setpointFor('cool'); toSetpoint = true; break
      case 'idle': head = 'Idle'; break
      case 'drying': head = 'Drying'; break
      case 'fan': head = 'Fan only'; break
      default: head = formatCanonicalToken(runningState)
    }
  } else if (mode !== null) {
    head = formatCanonicalToken(mode)
    if (mode !== 'dry' && mode !== 'fan_only') setpoint = setpointFor(mode === 'heat' ? 'heat' : mode === 'cool' ? 'cool' : 'either')
  } else {
    setpoint = setpointFor('either')
  }

  const parts: string[] = []
  if (head === null) {
    if (setpoint !== null) parts.push(`Set to ${temperature(setpoint)}`)
  } else if (toSetpoint && setpoint !== null) {
    parts.push(`${head} to ${temperature(setpoint)}`)
  } else {
    parts.push(head)
    if (setpoint !== null) parts.push(`set to ${temperature(setpoint)}`)
  }
  if (current !== null) parts.push(`room ${temperature(current)}`)
  return parts.join(' · ')
}

interface ClimateDeviceControlProps {
  device: TypedClimateDevice
  canControl: boolean
  compact?: boolean
  showExtraInfo?: boolean
}

const PRESET_ICONS: Record<string, React.ReactNode> = {
  schedule: <CalendarMonthIcon />,
  manual: <PanToolAltIcon />,
  boost: <FlashOnIcon />,
  comfort: <SentimentSatisfiedAltIcon />,
  eco: <NatureIcon />,
  away: <FlightTakeoffIcon />,
  complex: <WidgetsIcon />,
}

function getModeIcon(token: string): React.ReactElement {
  switch (token) {
    case 'system_off':
    case 'off':
      return <PowerSettingsNewIcon fontSize="small" />
    case 'heat':
      return <WhatshotIcon fontSize="small" />
    case 'cool':
      return <AcUnitIcon fontSize="small" />
    case 'dry':
      return <WaterDropIcon fontSize="small" />
    case 'fan_only':
    case 'fan':
      return <AirIcon fontSize="small" />
    case 'auto':
    case 'heat_cool':
    default:
      return <ThermostatAutoIcon fontSize="small" />
  }
}

const ClimateCapabilityKeys = {
  currentTemperature: 'climate.currentTemperature',
  targetTemperature: 'climate.targetTemperature',
  mode: 'climate.mode',
  runningState: 'climate.runningState',
  preset: 'climate.preset',
  position: 'climate.position',
  batteryLevel: 'climate.batteryLevel',
  batteryLow: 'climate.batteryLow',
  localTemperatureCalibration: 'climate.localTemperatureCalibration',
  workdaysSchedule: 'climate.workdaysSchedule',
  holidaysSchedule: 'climate.holidaysSchedule',
  childLock: 'climate.childLock',
  awayMode: 'climate.awayMode',
  autoLock: 'climate.autoLock',
  windowDetection: 'climate.windowDetection',
  ecoTemperature: 'climate.ecoTemperature',
  comfortTemperature: 'climate.comfortTemperature',
  awayPresetTemperature: 'climate.awayPresetTemperature',
  boostTime: 'climate.boostTime',
  awayPresetDays: 'climate.awayPresetDays',
  week: 'climate.week',
  currentHumidity: 'climate.currentHumidity',
  targetHumidity: 'climate.targetHumidity',
  fanMode: 'climate.fanMode',
  swingMode: 'climate.swingMode',
  swingHorizontalMode: 'climate.swingHorizontalMode',
  heatingSetpoint: 'climate.heatingSetpoint',
  coolingSetpoint: 'climate.coolingSetpoint',
} as const

export function ClimateDeviceControl({
  device,
  canControl,
  compact = false,
  showExtraInfo = true,
}: ClimateDeviceControlProps) {
  const { id: deviceId } = device
  const inDrawer = useDrawerPresentation() !== null
  const { colorScheme } = useColorScheme()
  const brand = colorScheme === 'dark' ? tokens.dark : tokens.light

  const model = buildCapabilityModel(device)

  const currentTempEntry = getCapability(model, ClimateCapabilityKeys.currentTemperature)
  const targetTempEntry = getCapability(model, ClimateCapabilityKeys.targetTemperature)
  const modeEntry = getCapability(model, ClimateCapabilityKeys.mode)
  const runningStateEntry = getCapability(model, ClimateCapabilityKeys.runningState)
  const presetEntry = getCapability(model, ClimateCapabilityKeys.preset)
  const positionEntry = getCapability(model, ClimateCapabilityKeys.position)
  const batteryLevelEntry = getCapability(model, ClimateCapabilityKeys.batteryLevel)
  const batteryLowEntry = getCapability(model, ClimateCapabilityKeys.batteryLow)

  const calibrationEntry = getCapability(model, ClimateCapabilityKeys.localTemperatureCalibration)
  const workdaysScheduleEntry = getCapability(model, ClimateCapabilityKeys.workdaysSchedule)
  const holidaysScheduleEntry = getCapability(model, ClimateCapabilityKeys.holidaysSchedule)
  const childLockEntry = getCapability(model, ClimateCapabilityKeys.childLock)
  const awayModeEntry = getCapability(model, ClimateCapabilityKeys.awayMode)
  const autoLockEntry = getCapability(model, ClimateCapabilityKeys.autoLock)
  const windowDetectionEntry = getCapability(model, ClimateCapabilityKeys.windowDetection)
  const ecoTemperatureEntry = getCapability(model, ClimateCapabilityKeys.ecoTemperature)
  const comfortTemperatureEntry = getCapability(model, ClimateCapabilityKeys.comfortTemperature)
  const awayPresetTemperatureEntry = getCapability(model, ClimateCapabilityKeys.awayPresetTemperature)
  const boostTimeEntry = getCapability(model, ClimateCapabilityKeys.boostTime)
  const awayPresetDaysEntry = getCapability(model, ClimateCapabilityKeys.awayPresetDays)
  const weekEntry = getCapability(model, ClimateCapabilityKeys.week)

  const currentHumidityEntry = getCapability(model, ClimateCapabilityKeys.currentHumidity)
  const targetHumidityEntry = getCapability(model, ClimateCapabilityKeys.targetHumidity)
  const fanModeEntry = getCapability(model, ClimateCapabilityKeys.fanMode)
  const swingModeEntry = getCapability(model, ClimateCapabilityKeys.swingMode)
  const swingHorizontalModeEntry = getCapability(model, ClimateCapabilityKeys.swingHorizontalMode)
  const heatingSetpointEntry = getCapability(model, ClimateCapabilityKeys.heatingSetpoint)
  const coolingSetpointEntry = getCapability(model, ClimateCapabilityKeys.coolingSetpoint)

  const enumText = (entry: CapabilityModelEntry | undefined): string | null =>
    entry?.value?.kind === CapabilityKind.Enum ? entry.value.text : null

  const localTemperatureCalibration = numberValue(calibrationEntry)
  const ecoTemperature = numberValue(ecoTemperatureEntry)
  const comfortTemperature = numberValue(comfortTemperatureEntry)
  const awayPresetTemperature = numberValue(awayPresetTemperatureEntry)
  const boostTime = numberValue(boostTimeEntry)
  const awayPresetDays = numberValue(awayPresetDaysEntry)
  const workdaysSchedule = textValue(workdaysScheduleEntry)
  const holidaysSchedule = textValue(holidaysScheduleEntry)
  const childLock = enumText(childLockEntry)
  const awayMode = enumText(awayModeEntry)
  const autoLock = enumText(autoLockEntry)
  const windowDetection = enumText(windowDetectionEntry)
  const week = enumText(weekEntry)
  const availableWeeks = weekEntry?.allowedTokens ?? null
  const hasWeekSelector = availableWeeks !== null && availableWeeks.length > 0

  const currentHumidity = numberValue(currentHumidityEntry)
  const targetHumidity = numberValue(targetHumidityEntry)
  const fanMode = enumText(fanModeEntry)
  const swingMode = enumText(swingModeEntry)
  const swingHorizontalMode = enumText(swingHorizontalModeEntry)
  const fanModeTokens = fanModeEntry?.allowedTokens ?? []
  const swingModeTokens = swingModeEntry?.allowedTokens ?? []
  const swingHorizontalModeTokens = swingHorizontalModeEntry?.allowedTokens ?? []
  const heatingSetpoint = numberValue(heatingSetpointEntry)
  const coolingSetpoint = numberValue(coolingSetpointEntry)

  const currentTemperature = numberValue(currentTempEntry)
  const occupiedHeatingSetpoint = numberValue(targetTempEntry)
  const position = numberValue(positionEntry)

  const systemMode = enumText(modeEntry)
  const runningState = enumText(runningStateEntry)
  const preset = enumText(presetEntry)
  const batteryLow = toggleValue(batteryLowEntry)

  const batteryLevel = numberValue(batteryLevelEntry)
  const showBattery = batteryLevelEntry !== undefined

  const canSetpoint = canControl && (targetTempEntry?.controllable ?? true)
  const canMode = canControl && (modeEntry?.controllable ?? true)
  const canPreset = canControl && (presetEntry?.controllable ?? true)

  const showModes = modeEntry !== undefined
  const showPresets = presetEntry !== undefined
  const showPosition = positionEntry !== undefined
  const hasAdvancedToggles =
    childLockEntry !== undefined ||
    awayModeEntry !== undefined ||
    autoLockEntry !== undefined ||
    windowDetectionEntry !== undefined

  const CHILD_LOCK_ON = 'locked'
  const ENABLED_ON = 'enabled'

  const systemModeTokens = modeEntry?.allowedTokens ?? []
  const presetTokens = presetEntry?.allowedTokens ?? []

  const [localSetpoint, setLocalSetpoint] = useServerSyncedState(occupiedHeatingSetpoint, 20)

  const targetHumidityMin = targetHumidityEntry?.min ?? 0
  const targetHumidityMax = targetHumidityEntry?.max ?? 100
  const [localTargetHumidity, setLocalTargetHumidity] = useServerSyncedState(targetHumidity, targetHumidityMin)

  const [editingField, setEditingField] = useState<string | null>(null)
  const [editValue, setEditValue] = useState<number | null>(null)
  const inlineGuard = useDecimalGuard()

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Climate, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
      setEditingField(null)
    },
  })

  function handleSetpointCommit(value: number) {
    if (!canSetpoint) return
    canonicalCommandMutation.mutate([canonicalNumber(ClimateCapabilityKeys.targetTemperature, value)])
  }

  function handleModeChange(mode: string) {
    if (!canMode) return
    canonicalCommandMutation.mutate([canonicalEnum(ClimateCapabilityKeys.mode, mode)])
  }

  function handlePresetChange(value: string) {
    if (!canPreset) return
    canonicalCommandMutation.mutate([canonicalEnum(ClimateCapabilityKeys.preset, value)])
  }

  function handleWeekChange(value: string) {
    if (!canControl || !(weekEntry?.controllable ?? true)) return
    canonicalCommandMutation.mutate([canonicalEnum(ClimateCapabilityKeys.week, value)])
  }

  function handleEnumToggle(entry: CapabilityModelEntry | undefined, checked: boolean, onToken: string, offToken: string) {
    if (!canControl || entry === undefined || !(entry.controllable ?? true)) return
    canonicalCommandMutation.mutate([canonicalEnum(entry.key, checked ? onToken : offToken)])
  }

  function handleEnumSelect(entry: CapabilityModelEntry | undefined, token: string) {
    if (!canControl || entry === undefined || !(entry.controllable ?? true)) return
    canonicalCommandMutation.mutate([canonicalEnum(entry.key, token)])
  }

  function handleTargetHumidityCommit(value: number) {
    if (!canControl || !(targetHumidityEntry?.controllable ?? true)) return
    canonicalCommandMutation.mutate([canonicalNumber(ClimateCapabilityKeys.targetHumidity, value)])
  }

  function handleSetpointStep(entry: CapabilityModelEntry | undefined, current: number | null, delta: number) {
    if (!canControl || entry === undefined || !(entry.controllable ?? true)) return
    const step = entry.step ?? 0.5
    const lo = entry.min ?? tempMin
    const hi = entry.max ?? tempMax
    const base = current ?? lo
    const next = Math.min(Math.max(Math.round((base + delta * step) / step) * step, lo), hi)
    if (next === current) return
    canonicalCommandMutation.mutate([canonicalNumber(entry.key, next)])
  }

  const startEditing = (field: string, value: number | null | undefined) => {
    if (!canControl) return
    setEditingField(field)
    setEditValue(value ?? null)
  }

  const cancelEditing = () => setEditingField(null)

  const NUMERIC_FIELD_KEYS: Record<string, string> = {
    eco_temperature: ClimateCapabilityKeys.ecoTemperature,
    comfort_temperature: ClimateCapabilityKeys.comfortTemperature,
    away_preset_temperature: ClimateCapabilityKeys.awayPresetTemperature,
    boost_time: ClimateCapabilityKeys.boostTime,
    away_preset_days: ClimateCapabilityKeys.awayPresetDays,
    local_temperature_calibration: ClimateCapabilityKeys.localTemperatureCalibration,
  }

  const commitEditing = (field: string) => {
    if (!canControl) return
    const val = editValue
    if (val !== null && !Number.isNaN(val) && !inlineGuard.blocked) {
      const key = NUMERIC_FIELD_KEYS[field]
      if (key) canonicalCommandMutation.mutate([canonicalNumber(key, val)])
    }
  }

  const handleWorkdaysScheduleChange = useCallback(
    (slots: ScheduleSlot[]) => {
      if (!canControl) return
      canonicalCommandMutation.mutate([canonicalText(ClimateCapabilityKeys.workdaysSchedule, serializeScheduleSlots(slots))])
    },
    [canControl, canonicalCommandMutation],
  )

  const handleHolidaysScheduleChange = useCallback(
    (slots: ScheduleSlot[]) => {
      if (!canControl) return
      canonicalCommandMutation.mutate([canonicalText(ClimateCapabilityKeys.holidaysSchedule, serializeScheduleSlots(slots))])
    },
    [canControl, canonicalCommandMutation],
  )

  const tempMin = targetTempEntry?.min ?? 5
  const tempMax = targetTempEntry?.max ?? 30
  const isPending = canonicalCommandMutation.isPending
  const stateLine = climateStateLine({
    mode: systemMode,
    runningState,
    current: currentTemperature,
    target: occupiedHeatingSetpoint,
    heatingSetpoint,
    coolingSetpoint,
  })

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Typography variant="body2" sx={{ fontWeight: 700 }}>
          {currentTemperature !== null ? formatNumber(currentTemperature, 'celsius') : '-- °C'}
        </Typography>
        {occupiedHeatingSetpoint !== null && (
          <Chip
            size="small"
            label={formatNumber(occupiedHeatingSetpoint, 'celsius')}
            color="primary"
            variant="outlined"
            sx={{ height: 20, fontSize: '0.7rem' }}
          />
        )}
        {systemMode && (
          <Typography variant="caption" color="textSecondary">
            {formatCanonicalToken(systemMode)}
          </Typography>
        )}
        {batteryLow && <Chip size="small" label="BAT" color="warning" sx={{ height: 20, fontSize: '0.7rem' }} />}
      </Box>
    )
  }

  const isSchedulePreset = preset === 'schedule'
  const isBoostPreset = preset === 'boost'
  const isAwayPreset = preset === 'away'
  const isEcoPreset = preset === 'eco'
  const isComfortPreset = preset === 'comfort'

  const renderInlineEdit = (field: string, label: string, unit: string) => {
    if (editingField === field) {
      return (
        <DecimalGuardContext value={inlineGuard.registry}>
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
            <DecimalField
              size="small"
              variant="standard"
              value={editValue}
              onChange={setEditValue}
              step={field === 'away_preset_days' ? 1 : null}
              min={field === 'local_temperature_calibration' ? -10 : null}
              max={field === 'local_temperature_calibration' ? 10 : null}
              autoFocus
              sx={{ width: 70 }}
              slotProps={{ input: { endAdornment: <InputAdornment position="end">{unit}</InputAdornment> } }}
            />
            <IconButton size="small" color="primary" onClick={() => commitEditing(field)} disabled={isPending || inlineGuard.blocked}>
              <CheckIcon fontSize="small" />
            </IconButton>
            <IconButton size="small" onClick={cancelEditing}>
              <CloseIcon fontSize="small" />
            </IconButton>
          </Box>
        </DecimalGuardContext>
      )
    }

    let value: number | null | undefined
    let color: 'success' | 'warning' | 'default' | 'primary' | 'info' = 'default'
    if (field === 'eco_temperature') { value = ecoTemperature; color = 'success' }
    if (field === 'comfort_temperature') { value = comfortTemperature; color = 'warning' }
    if (field === 'away_preset_temperature') { value = awayPresetTemperature; color = 'default' }
    if (field === 'boost_time') { value = boostTime; color = 'primary' }
    if (field === 'away_preset_days') { value = awayPresetDays; color = 'default' }
    if (field === 'local_temperature_calibration') { value = localTemperatureCalibration; color = 'info' }

    const isEditable = (field === 'eco_temperature' && isEcoPreset) ||
                       (field === 'comfort_temperature' && isComfortPreset) ||
                       (field === 'away_preset_temperature' && isAwayPreset) ||
                       (field === 'boost_time' && isBoostPreset) ||
                       (field === 'away_preset_days' && isAwayPreset) ||
                       (field === 'local_temperature_calibration')

    const displayValue = value !== null && value !== undefined
      ? (value > 0 && field === 'local_temperature_calibration' ? `+${formatNumber(value, unit)}` : formatNumber(value, unit))
      : (unit ? `-- ${unit}` : '--')
    const chipLabel = label ? `${label}: ${displayValue}` : displayValue

    return (
      <Chip
        label={chipLabel}
        size="small"
        variant="outlined"
        color={color}
        onClick={isEditable ? () => startEditing(field, value) : undefined}
        onDelete={isEditable ? () => startEditing(field, value) : undefined}
        deleteIcon={<EditIcon sx={{ fontSize: '12px !important' }} />}
        sx={{ cursor: isEditable ? 'pointer' : 'default' }}
      />
    )
  }

  const calibrationEdit = calibrationEntry !== undefined && (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 600 }}>Calibration:</Typography>
      {renderInlineEdit('local_temperature_calibration', '', '°C')}
    </Box>
  )
  const calibrationInline = calibrationEntry !== undefined && !inDrawer

  const hasHumidity = currentHumidityEntry !== undefined || targetHumidityEntry !== undefined
  const humidityBlock = hasHumidity && (
    <Box data-testid="climate-humidity" sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', alignItems: 'center' }}>
      {currentHumidityEntry !== undefined && (
        inDrawer ? (
          <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }} data-testid="climate-current-humidity">
            {`${currentHumidityEntry.label || 'Humidity'}: ${currentHumidity !== null ? withUnit(currentHumidity, currentHumidityEntry.unit, '%') : '--'}`}
          </Typography>
        ) : (
          <Chip
            data-testid="climate-current-humidity"
            size="small"
            variant="outlined"
            label={`${currentHumidityEntry.label || 'Humidity'}: ${currentHumidity !== null ? withUnit(currentHumidity, currentHumidityEntry.unit, '%') : '--'}`}
            sx={{ fontWeight: 700 }}
          />
        )
      )}
      {targetHumidityEntry !== undefined && (
        <Box data-testid="climate-target-humidity" sx={{ minWidth: 180, flex: '1 1 180px' }}>
          <Box sx={{ display: 'flex', justifyContent: 'space-between', mb: 0.5 }}>
            <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 600 }}>
              {targetHumidityEntry.label || 'Target humidity'}
            </Typography>
            <Typography variant="caption" color="textSecondary">
              {targetHumidity === null ? '—' : withUnit(localTargetHumidity, targetHumidityEntry.unit, '%')}
            </Typography>
          </Box>
          <Slider
            value={localTargetHumidity}
            onChange={(_, v) => setLocalTargetHumidity(v as number)}
            onChangeCommitted={(_, v) => handleTargetHumidityCommit(v as number)}
            disabled={!canControl || !(targetHumidityEntry.controllable ?? true) || isPending}
            min={targetHumidityMin}
            max={targetHumidityMax}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => withUnit(v, targetHumidityEntry.unit, '%')}
            aria-label={targetHumidityEntry.label || 'Target humidity'}
          />
        </Box>
      )}
    </Box>
  )

  const airSelectorRows: { entry: CapabilityModelEntry | undefined; tokens: string[]; current: string | null; testid: string; fallbackLabel: string }[] = [
    { entry: fanModeEntry, tokens: fanModeTokens, current: fanMode, testid: 'climate-fan-mode', fallbackLabel: 'Fan mode' },
    { entry: swingModeEntry, tokens: swingModeTokens, current: swingMode, testid: 'climate-swing-mode', fallbackLabel: 'Swing mode' },
    { entry: swingHorizontalModeEntry, tokens: swingHorizontalModeTokens, current: swingHorizontalMode, testid: 'climate-swing-horizontal-mode', fallbackLabel: 'Swing horizontal mode' },
  ]
  const airSelectorCount = airSelectorRows.filter(({ entry, tokens }) => entry !== undefined && tokens.length > 0).length
  const airSelectors = airSelectorRows.map(({ entry, tokens, current, testid, fallbackLabel }) =>
    entry === undefined || tokens.length === 0 ? null : (
      <Box key={testid} data-testid={testid}>
        <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>{entry.label || fallbackLabel}</Typography>
        <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
          {tokens.map((token) => (
            <Chip
              key={token}
              label={formatCanonicalToken(token)}
              onClick={() => handleEnumSelect(entry, token)}
              color={current === token ? 'primary' : 'default'}
              variant={current === token ? 'filled' : 'outlined'}
              size="small"
              disabled={!canControl || !(entry.controllable ?? true) || isPending}
            />
          ))}
        </Box>
      </Box>
    ),
  )

  return (
    <Stack spacing={4}>
      {stateLine !== '' && (
        <Typography variant="h5" component="p" sx={{ fontWeight: 700 }} data-testid="climate-state-line">
          {stateLine}
        </Typography>
      )}
      {showModes && (
        <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
          {systemModeTokens.map(mode => {
            const isSelected = systemMode === mode
            const selectedColor = mode === 'heat' ? 'error' : mode === 'cool' ? 'info' : 'primary'

            return (
              <Button
                key={mode}
                size="small"
                variant={isSelected ? 'contained' : 'outlined'}
                color={isSelected ? selectedColor : 'inherit'}
                startIcon={getModeIcon(mode)}
                aria-label={`Mode: ${formatCanonicalToken(mode)}`}
                aria-pressed={isSelected}
                onClick={() => handleModeChange(mode)}
                disabled={!canMode || isPending}
                sx={isSelected ? undefined : { color: 'text.secondary', borderColor: 'divider' }}
              >
                {formatCanonicalToken(mode)}
              </Button>
            )
          })}
        </Box>
      )}

      <Box sx={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'center', alignItems: 'center', gap: showPresets ? 4 : 0, py: 2 }}>
        <CircularSlider
          value={localSetpoint}
          hasValue={occupiedHeatingSetpoint !== null}
          min={tempMin}
          max={tempMax}
          onChange={setLocalSetpoint}
          onChangeCommitted={handleSetpointCommit}
          disabled={!canSetpoint || isPending}
          color={runningState?.toLowerCase() === 'heat' ? brand.danger : brand.primary}
          label={targetTempEntry?.label ?? 'Target temperature'}
          size={220}
        />

        {showPresets && (
        <Box sx={{ position: 'relative', width: 220, height: 220, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
          <Box
            sx={{
              width: 140,
              height: 140,
              borderRadius: '50%',
              bgcolor: 'surface.inset',
              border: '2px dashed',
              borderColor: 'divider',
              display: 'flex',
              flexDirection: 'column',
              alignItems: 'center',
              justifyContent: 'center',
              textAlign: 'center'
            }}
          >
            <Box sx={{ color: 'primary.main', mb: 0.5 }}>
              {preset && PRESET_ICONS[preset] ? PRESET_ICONS[preset] : <WidgetsIcon />}
            </Box>
            <Typography variant="subtitle2" color="textPrimary" sx={{ fontWeight: 700, lineHeight: 1.2 }}>
              {preset ? formatCanonicalToken(preset) : '—'}
            </Typography>
            <Typography variant="caption" color="textSecondary">
              {preset ? 'Active preset' : 'No active preset'}
            </Typography>
          </Box>

          {presetTokens.map((p, idx) => {
            const angle = (idx / presetTokens.length) * 2 * Math.PI - Math.PI / 2
            const r = 90
            const x = 110 + r * Math.cos(angle) - 18
            const y = 110 + r * Math.sin(angle) - 18
            const isActive = preset === p
            return (
              <Tooltip key={p} title={formatCanonicalToken(p)} arrow placement="top">
                <IconButton
                  size="small"
                  aria-label={`Preset: ${formatCanonicalToken(p)}`}
                  onClick={() => handlePresetChange(p)}
                  sx={{
                    position: 'absolute',
                    left: x,
                    top: y,
                    bgcolor: isActive ? 'primary.main' : 'background.paper',
                    color: isActive ? 'primary.contrastText' : 'text.secondary',
                    boxShadow: 2,
                    width: 36,
                    height: 36,
                    '&:hover': { bgcolor: isActive ? 'primary.dark' : 'surface.inset' },
                    zIndex: 3,
                    border: '1px solid',
                    borderColor: isActive ? 'primary.main' : 'divider'
                  }}
                  disabled={!canPreset || isPending}
                >
                  {PRESET_ICONS[p] || <WidgetsIcon fontSize="small" />}
                </IconButton>
              </Tooltip>
            )
          })}
        </Box>
        )}
      </Box>

      {(heatingSetpointEntry !== undefined || coolingSetpointEntry !== undefined) && (
        <Box data-testid="climate-setpoint-band" sx={{ display: 'flex', flexWrap: 'wrap', gap: 3, justifyContent: 'center' }}>
          {([
            { entry: heatingSetpointEntry, value: heatingSetpoint, testid: 'climate-heating-setpoint', fallbackLabel: 'Heating setpoint', accent: 'error.main' as const },
            { entry: coolingSetpointEntry, value: coolingSetpoint, testid: 'climate-cooling-setpoint', fallbackLabel: 'Cooling setpoint', accent: 'primary.main' as const },
          ]).map(({ entry, value, testid, fallbackLabel, accent }) =>
            entry === undefined ? null : (
              <Box key={testid} data-testid={testid} sx={{ display: 'flex', flexDirection: 'column', alignItems: 'center', gap: 0.5, minWidth: 140 }}>
                <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 600, textTransform: 'uppercase', letterSpacing: 0.5 }}>
                  {entry.label || fallbackLabel}
                </Typography>
                <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                  <IconButton
                    size="small"
                    aria-label={`decrease ${entry.label || fallbackLabel}`}
                    onClick={() => handleSetpointStep(entry, value, -1)}
                    disabled={!canControl || !(entry.controllable ?? true) || isPending}
                    sx={{ border: '1px solid', borderColor: 'divider' }}
                  >
                    <RemoveIcon fontSize="small" />
                  </IconButton>
                  <Typography variant="h6" sx={{ fontWeight: 700, minWidth: 64, textAlign: 'center', color: accent }}>
                    {value !== null ? withUnit(value, entry.unit, '°C') : '--'}
                  </Typography>
                  <IconButton
                    size="small"
                    aria-label={`increase ${entry.label || fallbackLabel}`}
                    onClick={() => handleSetpointStep(entry, value, 1)}
                    disabled={!canControl || !(entry.controllable ?? true) || isPending}
                    sx={{ border: '1px solid', borderColor: 'divider' }}
                  >
                    <AddIcon fontSize="small" />
                  </IconButton>
                </Box>
              </Box>
            ),
          )}
        </Box>
      )}

      {((showBattery && batteryLevel != null) || batteryLow || (showPosition && position !== null && position !== undefined)) && (
      <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', alignItems: 'center' }}>
        {showBattery && batteryLevel != null && (
          <Chip
            icon={<BatteryStdIcon />}
            label={formatNumber(batteryLevel, 'percent')}
            size="small"
            color={batteryLow ? 'error' : 'default'}
            variant="outlined"
            sx={{ fontWeight: 700 }}
            aria-label={`Battery: ${formatNumber(batteryLevel, 'percent')}${batteryLow ? ' (low)' : ''}`}
          />
        )}
        {batteryLow && <Chip label="Low battery" color="warning" size="small" variant="filled" sx={{ fontWeight: 700 }} />}
        {showPosition && position !== null && position !== undefined && <Chip label={`Valve ${formatNumber(position, 'percent')}`} size="small" variant="outlined" sx={{ fontWeight: 700 }} />}
      </Box>
      )}

      {(inDrawer ? hasHumidity : hasHumidity || airSelectorCount > 0) && (
        <Box data-testid="climate-air-handling" sx={inDrawer ? undefined : { pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
          {!inDrawer && (
            <Typography variant="subtitle2" color="textSecondary" sx={{ fontWeight: 700, display: 'block', mb: 1.5, textTransform: 'uppercase', letterSpacing: 0.5 }}>
              Air handling
            </Typography>
          )}
          <Stack spacing={2}>
            {humidityBlock}
            {!inDrawer && airSelectors}
          </Stack>
        </Box>
      )}
      {inDrawer && (airSelectorCount > 0 || calibrationEntry !== undefined) && (
        <DrawerSettings count={airSelectorCount + (calibrationEntry !== undefined ? 1 : 0)}>
          {calibrationEdit}
          {airSelectors}
        </DrawerSettings>
      )}

      {showExtraInfo && hasAdvancedToggles && (
        <Box data-testid="climate-advanced-toggles" sx={{ pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
          <Stack direction="row" spacing={3} sx={{ flexWrap: 'wrap', rowGap: 2 }}>
            {childLockEntry !== undefined && (
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                <ChildCareIcon fontSize="small" color="action" />
                <Typography variant="caption" sx={{ fontWeight: 600 }}>{childLockEntry.label || 'Child lock'}</Typography>
                <Switch size="small" checked={childLock === CHILD_LOCK_ON} onChange={(e) => handleEnumToggle(childLockEntry, e.target.checked, CHILD_LOCK_ON, 'unlocked')} disabled={!canControl || isPending} />
              </Box>
            )}
            {awayModeEntry !== undefined && (
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                <FlightTakeoffIcon fontSize="small" color="action" />
                <Typography variant="caption" sx={{ fontWeight: 600 }}>{awayModeEntry.label || 'Away mode'}</Typography>
                <Switch size="small" checked={awayMode === ENABLED_ON} onChange={(e) => handleEnumToggle(awayModeEntry, e.target.checked, ENABLED_ON, 'disabled')} disabled={!canControl || isPending} />
              </Box>
            )}
            {autoLockEntry !== undefined && (
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                <LockIcon fontSize="small" color="action" />
                <Typography variant="caption" sx={{ fontWeight: 600 }}>{autoLockEntry.label || 'Auto lock'}</Typography>
                <Switch size="small" checked={autoLock === ENABLED_ON} onChange={(e) => handleEnumToggle(autoLockEntry, e.target.checked, ENABLED_ON, 'disabled')} disabled={!canControl || isPending} />
              </Box>
            )}
            {windowDetectionEntry !== undefined && (
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                <WindowIcon fontSize="small" color="action" />
                <Typography variant="caption" sx={{ fontWeight: 600 }}>{windowDetectionEntry.label || 'Window detection'}</Typography>
                <Switch size="small" checked={windowDetection === ENABLED_ON} onChange={(e) => handleEnumToggle(windowDetectionEntry, e.target.checked, ENABLED_ON, 'disabled')} disabled={!canControl || isPending} />
              </Box>
            )}
          </Stack>
        </Box>
      )}

      {(calibrationInline || isBoostPreset || isAwayPreset || isEcoPreset || isComfortPreset || (isSchedulePreset && (showExtraInfo || hasWeekSelector))) && (
      <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 2, pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 2 }}>
          {calibrationInline && calibrationEdit}
          {(isBoostPreset || isAwayPreset || isEcoPreset || isComfortPreset) && (
            <>
              {calibrationInline && <Divider orientation="vertical" flexItem sx={{ mx: 0.5 }} />}
              {isEcoPreset && renderInlineEdit('eco_temperature', 'Eco', '°C')}
              {isComfortPreset && renderInlineEdit('comfort_temperature', 'Comfort', '°C')}
              {isAwayPreset && (
                <>
                  {renderInlineEdit('away_preset_temperature', 'Away temp', '°C')}
                  {renderInlineEdit('away_preset_days', 'Away days', 'd')}
                </>
              )}
              {isBoostPreset && renderInlineEdit('boost_time', 'Boost time', 's')}
            </>
          )}
        </Box>

        {isSchedulePreset && (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
            {hasWeekSelector && (
              <Tooltip title="Week mode">
                <ButtonGroup size="small" variant="outlined" disabled={!canControl || isPending}>
                  {availableWeeks.map((w) => (
                    <Button key={w} onClick={() => handleWeekChange(w)} variant={week === w ? 'contained' : 'outlined'} sx={{ py: 0, px: 1, fontSize: '0.65rem', minWidth: 40 }}>
                      {formatCanonicalToken(w)}
                    </Button>
                  ))}
                </ButtonGroup>
              </Tooltip>
            )}
            {showExtraInfo && (
            <Typography
              variant="caption"
              color="primary"
              sx={{ fontWeight: 700, cursor: 'pointer', '&:hover': { textDecoration: 'underline' }, ml: 1, textTransform: 'uppercase' }}
              onClick={() => {
                const el = document.getElementById('climate-schedules-section')
                el?.scrollIntoView({ behavior: 'smooth' })
              }}
            >
              Schedules ›
            </Typography>
            )}
          </Box>
        )}
      </Box>
      )}

      {isSchedulePreset && showExtraInfo && ((workdaysSchedule !== null && workdaysSchedule !== undefined) ||
       (holidaysSchedule !== null && holidaysSchedule !== undefined)) && (
        <Box id="climate-schedules-section" sx={{ pt: 2 }}>
          <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 700, display: 'block', mb: 2, textTransform: 'uppercase', letterSpacing: 0.5 }}>Schedules</Typography>
          <Stack spacing={3}>
            {workdaysSchedule !== null && workdaysSchedule !== undefined && (
              <ClimateScheduleEditor label="Workdays" slots={parseScheduleString(workdaysSchedule)} onChange={handleWorkdaysScheduleChange} disabled={!canControl || isPending} minTemp={tempMin} maxTemp={tempMax} />
            )}
            {holidaysSchedule !== null && holidaysSchedule !== undefined && (
              <ClimateScheduleEditor label="Holidays" slots={parseScheduleString(holidaysSchedule)} onChange={handleHolidaysScheduleChange} disabled={!canControl || isPending} minTemp={tempMin} maxTemp={tempMax} />
            )}
          </Stack>
        </Box>
      )}

      {showExtraInfo && (
        ecoTemperatureEntry !== undefined ||
        awayPresetTemperatureEntry !== undefined ||
        boostTimeEntry !== undefined ||
        awayPresetDaysEntry !== undefined ||
        weekEntry !== undefined ||
        (!isSchedulePreset && (workdaysScheduleEntry !== undefined || holidaysScheduleEntry !== undefined))
      ) && (
        <Box data-testid="climate-advanced-settings" sx={{ pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
          <Typography variant="subtitle2" color="textSecondary" sx={{ fontWeight: 700, display: 'block', mb: 1.5, textTransform: 'uppercase', letterSpacing: 0.5 }}>
            Advanced settings
          </Typography>
          <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', alignItems: 'center', mb: 2 }}>
            {ecoTemperatureEntry !== undefined && (
              <Chip data-testid="climate-eco-temperature" size="small" variant="outlined" color="success"
                label={`${ecoTemperatureEntry.label || 'Eco'}: ${ecoTemperature !== null ? withUnit(ecoTemperature, ecoTemperatureEntry.unit, '°C') : '--'}`} sx={{ fontWeight: 700 }} />
            )}
            {awayPresetTemperatureEntry !== undefined && (
              <Chip data-testid="climate-away-preset-temperature" size="small" variant="outlined"
                label={`${awayPresetTemperatureEntry.label || 'Away temp'}: ${awayPresetTemperature !== null ? withUnit(awayPresetTemperature, awayPresetTemperatureEntry.unit, '°C') : '--'}`} sx={{ fontWeight: 700 }} />
            )}
            {boostTimeEntry !== undefined && (
              <Chip data-testid="climate-boost-time" size="small" variant="outlined" color="primary"
                label={`${boostTimeEntry.label || 'Boost time'}: ${boostTime !== null ? withUnit(boostTime, boostTimeEntry.unit, 's') : '--'}`} sx={{ fontWeight: 700 }} />
            )}
            {awayPresetDaysEntry !== undefined && (
              <Chip data-testid="climate-away-preset-days" size="small" variant="outlined"
                label={`${awayPresetDaysEntry.label || 'Away days'}: ${awayPresetDays !== null ? withUnit(awayPresetDays, awayPresetDaysEntry.unit, 'd') : '--'}`} sx={{ fontWeight: 700 }} />
            )}
          </Box>
          {!isSchedulePreset && weekEntry !== undefined && availableWeeks && availableWeeks.length > 0 && (
            <Box data-testid="climate-week" sx={{ mb: 2 }}>
              <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>{weekEntry.label || 'Week'}</Typography>
              <ButtonGroup size="small" variant="outlined" disabled={!canControl || !(weekEntry.controllable ?? true) || isPending}>
                {availableWeeks.map((w) => (
                  <Button key={w} onClick={() => handleWeekChange(w)} variant={week === w ? 'contained' : 'outlined'} sx={{ py: 0, px: 1, fontSize: '0.65rem', minWidth: 40 }}>
                    {formatCanonicalToken(w)}
                  </Button>
                ))}
              </ButtonGroup>
            </Box>
          )}
          {!isSchedulePreset && (workdaysScheduleEntry !== undefined || holidaysScheduleEntry !== undefined) && (
            <Stack spacing={3} data-testid="climate-advanced-schedules">
              {workdaysScheduleEntry !== undefined && (
                <ClimateScheduleEditor label="Workdays" slots={parseScheduleString(workdaysSchedule ?? '')} onChange={handleWorkdaysScheduleChange} disabled={!canControl || !(workdaysScheduleEntry.controllable ?? true) || isPending} minTemp={tempMin} maxTemp={tempMax} />
              )}
              {holidaysScheduleEntry !== undefined && (
                <ClimateScheduleEditor label="Holidays" slots={parseScheduleString(holidaysSchedule ?? '')} onChange={handleHolidaysScheduleChange} disabled={!canControl || !(holidaysScheduleEntry.controllable ?? true) || isPending} minTemp={tempMin} maxTemp={tempMax} />
              )}
            </Stack>
          )}
        </Box>
      )}
    </Stack>
  )
}
