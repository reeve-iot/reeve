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
  isControllable,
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

type SetpointKind = 'heat' | 'cool' | 'either'

interface StateHead {
  head: string | null
  setpoint: number | null
  toSetpoint: boolean
}

function setpointFor(facts: ClimateStateFacts, kind: SetpointKind): number | null {
  const preferred = kind === 'heat' ? facts.heatingSetpoint : kind === 'cool' ? facts.coolingSetpoint : null
  return preferred ?? facts.target
}

function runningStateHead(facts: ClimateStateFacts, runningState: string): StateHead {
  switch (runningState) {
    case 'heat':
      return { head: 'Heating', setpoint: setpointFor(facts, 'heat'), toSetpoint: true }
    case 'cool':
      return { head: 'Cooling', setpoint: setpointFor(facts, 'cool'), toSetpoint: true }
    case 'idle':
      return { head: 'Idle', setpoint: null, toSetpoint: false }
    case 'drying':
      return { head: 'Drying', setpoint: null, toSetpoint: false }
    case 'fan':
      return { head: 'Fan only', setpoint: null, toSetpoint: false }
    default:
      return { head: formatCanonicalToken(runningState), setpoint: null, toSetpoint: false }
  }
}

function modeSetpointKind(mode: string): SetpointKind {
  if (mode === 'heat') return 'heat'
  return mode === 'cool' ? 'cool' : 'either'
}

function modeStateHead(facts: ClimateStateFacts, mode: string): StateHead {
  const setpoint = mode !== 'dry' && mode !== 'fan_only' ? setpointFor(facts, modeSetpointKind(mode)) : null
  return { head: formatCanonicalToken(mode), setpoint, toSetpoint: false }
}

function resolveStateHead(facts: ClimateStateFacts): StateHead {
  const { mode, runningState } = facts
  if (mode !== null && OFF_MODES.has(mode)) {
    return { head: OFF_LABEL, setpoint: setpointFor(facts, 'either'), toSetpoint: false }
  }
  if (runningState !== null && runningState !== '') return runningStateHead(facts, runningState)
  if (mode !== null) return modeStateHead(facts, mode)
  return { head: null, setpoint: setpointFor(facts, 'either'), toSetpoint: false }
}

function stateHeadParts({ head, setpoint, toSetpoint }: StateHead, temperature: (value: number) => string): string[] {
  if (head === null) return setpoint !== null ? [`Set to ${temperature(setpoint)}`] : []
  if (toSetpoint && setpoint !== null) return [`${head} to ${temperature(setpoint)}`]
  return setpoint !== null ? [head, `set to ${temperature(setpoint)}`] : [head]
}

function climateStateLine(facts: ClimateStateFacts): string {
  const temperature = (value: number) => formatNumber(value, 'celsius')
  const parts = stateHeadParts(resolveStateHead(facts), temperature)
  if (facts.current !== null) parts.push(`room ${temperature(facts.current)}`)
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

const enumText = (entry: CapabilityModelEntry | undefined): string | null =>
  entry?.value?.kind === CapabilityKind.Enum ? entry.value.text : null

function readClimateEntries(device: TypedClimateDevice) {
  const model = buildCapabilityModel(device)
  const entryOf = (key: string) => getCapability(model, key)
  return {
    currentTempEntry: entryOf(ClimateCapabilityKeys.currentTemperature),
    targetTempEntry: entryOf(ClimateCapabilityKeys.targetTemperature),
    modeEntry: entryOf(ClimateCapabilityKeys.mode),
    runningStateEntry: entryOf(ClimateCapabilityKeys.runningState),
    presetEntry: entryOf(ClimateCapabilityKeys.preset),
    positionEntry: entryOf(ClimateCapabilityKeys.position),
    batteryLevelEntry: entryOf(ClimateCapabilityKeys.batteryLevel),
    batteryLowEntry: entryOf(ClimateCapabilityKeys.batteryLow),
    calibrationEntry: entryOf(ClimateCapabilityKeys.localTemperatureCalibration),
    workdaysScheduleEntry: entryOf(ClimateCapabilityKeys.workdaysSchedule),
    holidaysScheduleEntry: entryOf(ClimateCapabilityKeys.holidaysSchedule),
    childLockEntry: entryOf(ClimateCapabilityKeys.childLock),
    awayModeEntry: entryOf(ClimateCapabilityKeys.awayMode),
    autoLockEntry: entryOf(ClimateCapabilityKeys.autoLock),
    windowDetectionEntry: entryOf(ClimateCapabilityKeys.windowDetection),
    ecoTemperatureEntry: entryOf(ClimateCapabilityKeys.ecoTemperature),
    comfortTemperatureEntry: entryOf(ClimateCapabilityKeys.comfortTemperature),
    awayPresetTemperatureEntry: entryOf(ClimateCapabilityKeys.awayPresetTemperature),
    boostTimeEntry: entryOf(ClimateCapabilityKeys.boostTime),
    awayPresetDaysEntry: entryOf(ClimateCapabilityKeys.awayPresetDays),
    weekEntry: entryOf(ClimateCapabilityKeys.week),
    currentHumidityEntry: entryOf(ClimateCapabilityKeys.currentHumidity),
    targetHumidityEntry: entryOf(ClimateCapabilityKeys.targetHumidity),
    fanModeEntry: entryOf(ClimateCapabilityKeys.fanMode),
    swingModeEntry: entryOf(ClimateCapabilityKeys.swingMode),
    swingHorizontalModeEntry: entryOf(ClimateCapabilityKeys.swingHorizontalMode),
    heatingSetpointEntry: entryOf(ClimateCapabilityKeys.heatingSetpoint),
    coolingSetpointEntry: entryOf(ClimateCapabilityKeys.coolingSetpoint),
  }
}

type ClimateEntries = ReturnType<typeof readClimateEntries>

function readClimateValues(entries: ClimateEntries) {
  const availableWeeks = entries.weekEntry?.allowedTokens ?? null
  return {
    localTemperatureCalibration: numberValue(entries.calibrationEntry),
    ecoTemperature: numberValue(entries.ecoTemperatureEntry),
    comfortTemperature: numberValue(entries.comfortTemperatureEntry),
    awayPresetTemperature: numberValue(entries.awayPresetTemperatureEntry),
    boostTime: numberValue(entries.boostTimeEntry),
    awayPresetDays: numberValue(entries.awayPresetDaysEntry),
    workdaysSchedule: textValue(entries.workdaysScheduleEntry),
    holidaysSchedule: textValue(entries.holidaysScheduleEntry),
    childLock: enumText(entries.childLockEntry),
    awayMode: enumText(entries.awayModeEntry),
    autoLock: enumText(entries.autoLockEntry),
    windowDetection: enumText(entries.windowDetectionEntry),
    week: enumText(entries.weekEntry),
    availableWeeks,
    hasWeekSelector: availableWeeks !== null && availableWeeks.length > 0,
    currentHumidity: numberValue(entries.currentHumidityEntry),
    targetHumidity: numberValue(entries.targetHumidityEntry),
    fanMode: enumText(entries.fanModeEntry),
    swingMode: enumText(entries.swingModeEntry),
    swingHorizontalMode: enumText(entries.swingHorizontalModeEntry),
    fanModeTokens: entries.fanModeEntry?.allowedTokens ?? [],
    swingModeTokens: entries.swingModeEntry?.allowedTokens ?? [],
    swingHorizontalModeTokens: entries.swingHorizontalModeEntry?.allowedTokens ?? [],
    heatingSetpoint: numberValue(entries.heatingSetpointEntry),
    coolingSetpoint: numberValue(entries.coolingSetpointEntry),
    currentTemperature: numberValue(entries.currentTempEntry),
    occupiedHeatingSetpoint: numberValue(entries.targetTempEntry),
    position: numberValue(entries.positionEntry),
    systemMode: enumText(entries.modeEntry),
    runningState: enumText(entries.runningStateEntry),
    preset: enumText(entries.presetEntry),
    batteryLow: toggleValue(entries.batteryLowEntry),
    batteryLevel: numberValue(entries.batteryLevelEntry),
    systemModeTokens: entries.modeEntry?.allowedTokens ?? [],
    presetTokens: entries.presetEntry?.allowedTokens ?? [],
  }
}

type ClimateValues = ReturnType<typeof readClimateValues>

function deriveClimateFlags(entries: ClimateEntries, values: ClimateValues, canControl: boolean) {
  const { preset } = values
  return {
    showBattery: entries.batteryLevelEntry !== undefined,
    canSetpoint: isControllable(canControl, entries.targetTempEntry),
    canMode: isControllable(canControl, entries.modeEntry),
    canPreset: isControllable(canControl, entries.presetEntry),
    showModes: entries.modeEntry !== undefined,
    showPresets: entries.presetEntry !== undefined,
    showPosition: entries.positionEntry !== undefined,
    hasHumidity: entries.currentHumidityEntry !== undefined || entries.targetHumidityEntry !== undefined,
    hasAdvancedToggles:
      entries.childLockEntry !== undefined ||
      entries.awayModeEntry !== undefined ||
      entries.autoLockEntry !== undefined ||
      entries.windowDetectionEntry !== undefined,
    targetHumidityMin: entries.targetHumidityEntry?.min ?? 0,
    targetHumidityMax: entries.targetHumidityEntry?.max ?? 100,
    tempMin: entries.targetTempEntry?.min ?? 5,
    tempMax: entries.targetTempEntry?.max ?? 30,
    isSchedulePreset: preset === 'schedule',
    isBoostPreset: preset === 'boost',
    isAwayPreset: preset === 'away',
    isEcoPreset: preset === 'eco',
    isComfortPreset: preset === 'comfort',
  }
}

const CHILD_LOCK_ON = 'locked'
const ENABLED_ON = 'enabled'

const NUMERIC_FIELD_KEYS: Record<string, string> = {
  eco_temperature: ClimateCapabilityKeys.ecoTemperature,
  comfort_temperature: ClimateCapabilityKeys.comfortTemperature,
  away_preset_temperature: ClimateCapabilityKeys.awayPresetTemperature,
  boost_time: ClimateCapabilityKeys.boostTime,
  away_preset_days: ClimateCapabilityKeys.awayPresetDays,
  local_temperature_calibration: ClimateCapabilityKeys.localTemperatureCalibration,
}

type ClimateMutation = { mutate: (values: DeviceCommandValue[]) => void }

function canCommandEntry(canControl: boolean, entry: CapabilityModelEntry | undefined): entry is CapabilityModelEntry {
  return canControl && entry !== undefined && (entry.controllable ?? true)
}

function steppedSetpoint(entry: CapabilityModelEntry, current: number | null, delta: number, tempMin: number, tempMax: number): number {
  const step = entry.step ?? 0.5
  const lo = entry.min ?? tempMin
  const hi = entry.max ?? tempMax
  const base = current ?? lo
  return Math.min(Math.max(Math.round((base + delta * step) / step) * step, lo), hi)
}

interface ClimateHandlerInputs {
  canControl: boolean
  mutation: ClimateMutation
  entries: ClimateEntries
  flags: ReturnType<typeof deriveClimateFlags>
}

function createClimateHandlers({ canControl, mutation, entries, flags }: ClimateHandlerInputs) {
  const { weekEntry, targetHumidityEntry } = entries
  return {
    handleSetpointCommit(value: number) {
      if (!flags.canSetpoint) return
      mutation.mutate([canonicalNumber(ClimateCapabilityKeys.targetTemperature, value)])
    },
    handleModeChange(mode: string) {
      if (!flags.canMode) return
      mutation.mutate([canonicalEnum(ClimateCapabilityKeys.mode, mode)])
    },
    handlePresetChange(value: string) {
      if (!flags.canPreset) return
      mutation.mutate([canonicalEnum(ClimateCapabilityKeys.preset, value)])
    },
    handleWeekChange(value: string) {
      if (!canControl || !(weekEntry?.controllable ?? true)) return
      mutation.mutate([canonicalEnum(ClimateCapabilityKeys.week, value)])
    },
    handleEnumToggle(entry: CapabilityModelEntry | undefined, checked: boolean, onToken: string, offToken: string) {
      if (!canCommandEntry(canControl, entry)) return
      mutation.mutate([canonicalEnum(entry.key, checked ? onToken : offToken)])
    },
    handleEnumSelect(entry: CapabilityModelEntry | undefined, token: string) {
      if (!canCommandEntry(canControl, entry)) return
      mutation.mutate([canonicalEnum(entry.key, token)])
    },
    handleTargetHumidityCommit(value: number) {
      if (!canControl || !(targetHumidityEntry?.controllable ?? true)) return
      mutation.mutate([canonicalNumber(ClimateCapabilityKeys.targetHumidity, value)])
    },
    handleSetpointStep(entry: CapabilityModelEntry | undefined, current: number | null, delta: number) {
      if (!canCommandEntry(canControl, entry)) return
      const next = steppedSetpoint(entry, current, delta, flags.tempMin, flags.tempMax)
      if (next === current) return
      mutation.mutate([canonicalNumber(entry.key, next)])
    },
  }
}

function useClimateControl({
  device,
  canControl,
  showExtraInfo,
}: {
  device: TypedClimateDevice
  canControl: boolean
  showExtraInfo: boolean
}) {
  const { id: deviceId } = device
  const inDrawer = useDrawerPresentation() !== null
  const { colorScheme } = useColorScheme()
  const brand = colorScheme === 'dark' ? tokens.dark : tokens.light

  const entries = readClimateEntries(device)
  const values = readClimateValues(entries)
  const flags = deriveClimateFlags(entries, values, canControl)

  const [localSetpoint, setLocalSetpoint] = useServerSyncedState(values.occupiedHeatingSetpoint, 20)

  const [localTargetHumidity, setLocalTargetHumidity] = useServerSyncedState(
    values.targetHumidity,
    flags.targetHumidityMin,
  )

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

  const handlers = createClimateHandlers({ canControl, mutation: canonicalCommandMutation, entries, flags })

  const startEditing = (field: string, value: number | null | undefined) => {
    if (!canControl) return
    setEditingField(field)
    setEditValue(value ?? null)
  }

  const cancelEditing = () => setEditingField(null)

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

  const stateLine = climateStateLine({
    mode: values.systemMode,
    runningState: values.runningState,
    current: values.currentTemperature,
    target: values.occupiedHeatingSetpoint,
    heatingSetpoint: values.heatingSetpoint,
    coolingSetpoint: values.coolingSetpoint,
  })

  return {
    ...entries,
    ...values,
    ...flags,
    ...handlers,
    canControl,
    showExtraInfo,
    inDrawer,
    brand,
    localSetpoint,
    setLocalSetpoint,
    localTargetHumidity,
    setLocalTargetHumidity,
    editingField,
    editValue,
    setEditValue,
    inlineGuard,
    startEditing,
    cancelEditing,
    commitEditing,
    handleWorkdaysScheduleChange,
    handleHolidaysScheduleChange,
    isPending: canonicalCommandMutation.isPending,
    stateLine,
  }
}

type ClimateContext = ReturnType<typeof useClimateControl>

function renderCompact(c: ClimateContext) {
  const { batteryLow, currentTemperature, occupiedHeatingSetpoint, systemMode } = c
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

function renderStateLine(c: ClimateContext) {
  const { stateLine } = c
  if (!(stateLine !== '')) return null
  return (
    <Typography variant="h5" component="p" sx={{ fontWeight: 700 }} data-testid="climate-state-line">
      {stateLine}
    </Typography>
  )
}

function renderSetpointDial(c: ClimateContext) {
  const { brand, canSetpoint, handleSetpointCommit, isPending, localSetpoint, occupiedHeatingSetpoint, runningState, setLocalSetpoint, targetTempEntry, tempMax, tempMin } = c
  return (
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
  )
}

function renderSetpointBand(c: ClimateContext) {
  const { canControl, coolingSetpoint, coolingSetpointEntry, handleSetpointStep, heatingSetpoint, heatingSetpointEntry, isPending } = c
  if (!(heatingSetpointEntry !== undefined || coolingSetpointEntry !== undefined)) return null
  return (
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
  )
}

function renderBatteryRow(c: ClimateContext) {
  const { batteryLevel, batteryLow, position, showBattery, showPosition } = c
  if (!((showBattery && batteryLevel != null) || batteryLow || (showPosition && position !== null && position !== undefined))) return null
  return (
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
  )
}

function renderModes(c: ClimateContext) {
  const { showModes, systemModeTokens, systemMode, canMode, isPending, handleModeChange } = c
  if (!showModes) return null
  return (
    <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
      {systemModeTokens.map((mode) => {
        const isSelected = systemMode === mode
        const selectedColor = modeSelectedColor(mode)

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
  )
}

function modeSelectedColor(mode: string): 'error' | 'info' | 'primary' {
  if (mode === 'heat') return 'error'
  return mode === 'cool' ? 'info' : 'primary'
}

function presetButtonSx(isActive: boolean, x: number, y: number) {
  return {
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
    borderColor: isActive ? 'primary.main' : 'divider',
  } as const
}

function renderPresetButton(c: ClimateContext, p: string, idx: number) {
  const { presetTokens, preset, canPreset, isPending, handlePresetChange } = c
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
        sx={presetButtonSx(isActive, x, y)}
        disabled={!canPreset || isPending}
      >
        {PRESET_ICONS[p] || <WidgetsIcon fontSize="small" />}
      </IconButton>
    </Tooltip>
  )
}

function renderPresetRing(c: ClimateContext) {
  const { showPresets, preset, presetTokens } = c
  if (!showPresets) return null
  return (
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

      {presetTokens.map((p, idx) => renderPresetButton(c, p, idx))}
    </Box>
  )
}

function renderSetpointAndPresets(c: ClimateContext) {
  return (
    <Box sx={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'center', alignItems: 'center', gap: c.showPresets ? 4 : 0, py: 2 }}>
      {renderSetpointDial(c)}

      {renderPresetRing(c)}
    </Box>
  )
}

function renderAdvancedToggle(
  c: ClimateContext,
  entry: CapabilityModelEntry | undefined,
  icon: React.ReactNode,
  fallbackLabel: string,
  checked: boolean,
  onToken: string,
  offToken: string,
) {
  const { canControl, isPending, handleEnumToggle } = c
  if (entry === undefined) return null
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      {icon}
      <Typography variant="caption" sx={{ fontWeight: 600 }}>{entry.label || fallbackLabel}</Typography>
      <Switch size="small" checked={checked} onChange={(e) => handleEnumToggle(entry, e.target.checked, onToken, offToken)} disabled={!canControl || isPending} />
    </Box>
  )
}

function renderAdvancedToggles(c: ClimateContext) {
  const { showExtraInfo, hasAdvancedToggles, childLockEntry, childLock, awayModeEntry, awayMode, autoLockEntry, autoLock, windowDetectionEntry, windowDetection } = c
  if (!(showExtraInfo && hasAdvancedToggles)) return null
  return (
    <Box data-testid="climate-advanced-toggles" sx={{ pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
      <Stack direction="row" spacing={3} sx={{ flexWrap: 'wrap', rowGap: 2 }}>
        {renderAdvancedToggle(c, childLockEntry, <ChildCareIcon fontSize="small" color="action" />, 'Child lock', childLock === CHILD_LOCK_ON, CHILD_LOCK_ON, 'unlocked')}
        {renderAdvancedToggle(c, awayModeEntry, <FlightTakeoffIcon fontSize="small" color="action" />, 'Away mode', awayMode === ENABLED_ON, ENABLED_ON, 'disabled')}
        {renderAdvancedToggle(c, autoLockEntry, <LockIcon fontSize="small" color="action" />, 'Auto lock', autoLock === ENABLED_ON, ENABLED_ON, 'disabled')}
        {renderAdvancedToggle(c, windowDetectionEntry, <WindowIcon fontSize="small" color="action" />, 'Window detection', windowDetection === ENABLED_ON, ENABLED_ON, 'disabled')}
      </Stack>
    </Box>
  )
}

function renderCalibrationEdit(c: ClimateContext) {
  if (c.calibrationEntry === undefined) return null
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 600 }}>Calibration:</Typography>
      {renderInlineEdit(c, 'local_temperature_calibration', '', '°C')}
    </Box>
  )
}

function renderInlineEditor(c: ClimateContext, field: string, unit: string) {
  const { inlineGuard, editValue, setEditValue, commitEditing, cancelEditing, isPending } = c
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

type InlineChipColor = 'success' | 'warning' | 'default' | 'primary' | 'info'

function inlineFieldDisplay(c: ClimateContext, field: string): { value: number | null | undefined; color: InlineChipColor } {
  switch (field) {
    case 'eco_temperature':
      return { value: c.ecoTemperature, color: 'success' }
    case 'comfort_temperature':
      return { value: c.comfortTemperature, color: 'warning' }
    case 'away_preset_temperature':
      return { value: c.awayPresetTemperature, color: 'default' }
    case 'boost_time':
      return { value: c.boostTime, color: 'primary' }
    case 'away_preset_days':
      return { value: c.awayPresetDays, color: 'default' }
    case 'local_temperature_calibration':
      return { value: c.localTemperatureCalibration, color: 'info' }
    default:
      return { value: undefined, color: 'default' }
  }
}

function isInlineFieldEditable(c: ClimateContext, field: string): boolean {
  switch (field) {
    case 'eco_temperature':
      return c.isEcoPreset
    case 'comfort_temperature':
      return c.isComfortPreset
    case 'away_preset_temperature':
    case 'away_preset_days':
      return c.isAwayPreset
    case 'boost_time':
      return c.isBoostPreset
    case 'local_temperature_calibration':
      return true
    default:
      return false
  }
}

function inlineDisplayValue(value: number | null | undefined, field: string, unit: string): string {
  if (value === null || value === undefined) return unit ? `-- ${unit}` : '--'
  return value > 0 && field === 'local_temperature_calibration' ? `+${formatNumber(value, unit)}` : formatNumber(value, unit)
}

function renderInlineEdit(c: ClimateContext, field: string, label: string, unit: string) {
  if (c.editingField === field) return renderInlineEditor(c, field, unit)

  const { startEditing } = c
  const { value, color } = inlineFieldDisplay(c, field)
  const isEditable = isInlineFieldEditable(c, field)
  const displayValue = inlineDisplayValue(value, field, unit)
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

function humidityLabel(entry: CapabilityModelEntry, humidity: number | null): string {
  return `${entry.label || 'Humidity'}: ${humidity !== null ? withUnit(humidity, entry.unit, '%') : '--'}`
}

function renderCurrentHumidity(c: ClimateContext) {
  const { currentHumidityEntry, currentHumidity, inDrawer } = c
  if (currentHumidityEntry === undefined) return null
  return inDrawer ? (
    <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }} data-testid="climate-current-humidity">
      {humidityLabel(currentHumidityEntry, currentHumidity)}
    </Typography>
  ) : (
    <Chip
      data-testid="climate-current-humidity"
      size="small"
      variant="outlined"
      label={humidityLabel(currentHumidityEntry, currentHumidity)}
      sx={{ fontWeight: 700 }}
    />
  )
}

function renderTargetHumidity(c: ClimateContext) {
  const { targetHumidityEntry, targetHumidity, localTargetHumidity, setLocalTargetHumidity, handleTargetHumidityCommit, canControl, isPending, targetHumidityMin, targetHumidityMax } = c
  if (targetHumidityEntry === undefined) return null
  return (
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
  )
}

function renderHumidityBlock(c: ClimateContext) {
  if (!c.hasHumidity) return false
  return (
    <Box data-testid="climate-humidity" sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', alignItems: 'center' }}>
      {renderCurrentHumidity(c)}
      {renderTargetHumidity(c)}
    </Box>
  )
}

interface AirSelectorRow {
  entry: CapabilityModelEntry | undefined
  tokens: string[]
  current: string | null
  testid: string
  fallbackLabel: string
}

function airSelectorRowsOf(c: ClimateContext): AirSelectorRow[] {
  return [
    { entry: c.fanModeEntry, tokens: c.fanModeTokens, current: c.fanMode, testid: 'climate-fan-mode', fallbackLabel: 'Fan mode' },
    { entry: c.swingModeEntry, tokens: c.swingModeTokens, current: c.swingMode, testid: 'climate-swing-mode', fallbackLabel: 'Swing mode' },
    { entry: c.swingHorizontalModeEntry, tokens: c.swingHorizontalModeTokens, current: c.swingHorizontalMode, testid: 'climate-swing-horizontal-mode', fallbackLabel: 'Swing horizontal mode' },
  ]
}

function renderAirSelectors(c: ClimateContext) {
  const { canControl, isPending, handleEnumSelect } = c
  return airSelectorRowsOf(c).map(({ entry, tokens, current, testid, fallbackLabel }) =>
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
}

function airSelectorCountOf(c: ClimateContext): number {
  return airSelectorRowsOf(c).filter(({ entry, tokens }) => entry !== undefined && tokens.length > 0).length
}

function renderWeekButtons(c: ClimateContext) {
  const { availableWeeks, week, handleWeekChange } = c
  return availableWeeks?.map((w) => (
    <Button key={w} onClick={() => handleWeekChange(w)} variant={week === w ? 'contained' : 'outlined'} sx={{ py: 0, px: 1, fontSize: '0.65rem', minWidth: 40 }}>
      {formatCanonicalToken(w)}
    </Button>
  ))
}

function renderPresetEdits(c: ClimateContext) {
  const { isEcoPreset, isComfortPreset, isAwayPreset, isBoostPreset } = c
  return (
    <>
      {isEcoPreset && renderInlineEdit(c, 'eco_temperature', 'Eco', '°C')}
      {isComfortPreset && renderInlineEdit(c, 'comfort_temperature', 'Comfort', '°C')}
      {isAwayPreset && (
        <>
          {renderInlineEdit(c, 'away_preset_temperature', 'Away temp', '°C')}
          {renderInlineEdit(c, 'away_preset_days', 'Away days', 'd')}
        </>
      )}
      {isBoostPreset && renderInlineEdit(c, 'boost_time', 'Boost time', 's')}
    </>
  )
}

function renderFooterLeft(c: ClimateContext, calibrationInline: boolean) {
  const { isBoostPreset, isAwayPreset, isEcoPreset, isComfortPreset } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 2 }}>
      {calibrationInline && renderCalibrationEdit(c)}
      {(isBoostPreset || isAwayPreset || isEcoPreset || isComfortPreset) && (
        <>
          {calibrationInline && <Divider orientation="vertical" flexItem sx={{ mx: 0.5 }} />}
          {renderPresetEdits(c)}
        </>
      )}
    </Box>
  )
}

function renderFooterSchedule(c: ClimateContext) {
  const { isSchedulePreset, hasWeekSelector, canControl, isPending, showExtraInfo } = c
  if (!isSchedulePreset) return null
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      {hasWeekSelector && (
        <Tooltip title="Week mode">
          <ButtonGroup size="small" variant="outlined" disabled={!canControl || isPending}>
            {renderWeekButtons(c)}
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
  )
}

function renderFooterRow(c: ClimateContext) {
  const { isBoostPreset, isAwayPreset, isEcoPreset, isComfortPreset, isSchedulePreset, showExtraInfo, hasWeekSelector, calibrationEntry, inDrawer } = c
  const calibrationInline = calibrationEntry !== undefined && !inDrawer
  if (!(calibrationInline || isBoostPreset || isAwayPreset || isEcoPreset || isComfortPreset || (isSchedulePreset && (showExtraInfo || hasWeekSelector)))) return null
  return (
    <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 2, pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
      {renderFooterLeft(c, calibrationInline)}

      {renderFooterSchedule(c)}
    </Box>
  )
}

function renderAdvancedChips(c: ClimateContext) {
  const { ecoTemperatureEntry, ecoTemperature, awayPresetTemperatureEntry, awayPresetTemperature, boostTimeEntry, boostTime, awayPresetDaysEntry, awayPresetDays } = c
  return (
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
  )
}

function renderAdvancedWeek(c: ClimateContext) {
  const { isSchedulePreset, weekEntry, availableWeeks, canControl, isPending } = c
  if (!(!isSchedulePreset && weekEntry !== undefined && availableWeeks && availableWeeks.length > 0)) return null
  return (
    <Box data-testid="climate-week" sx={{ mb: 2 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>{weekEntry.label || 'Week'}</Typography>
      <ButtonGroup size="small" variant="outlined" disabled={!canControl || !(weekEntry.controllable ?? true) || isPending}>
        {renderWeekButtons(c)}
      </ButtonGroup>
    </Box>
  )
}

function renderAdvancedSchedules(c: ClimateContext) {
  const { isSchedulePreset, workdaysScheduleEntry, holidaysScheduleEntry, workdaysSchedule, holidaysSchedule, handleWorkdaysScheduleChange, handleHolidaysScheduleChange, canControl, isPending, tempMin, tempMax } = c
  if (!(!isSchedulePreset && (workdaysScheduleEntry !== undefined || holidaysScheduleEntry !== undefined))) return null
  return (
    <Stack spacing={3} data-testid="climate-advanced-schedules">
      {workdaysScheduleEntry !== undefined && (
        <ClimateScheduleEditor label="Workdays" slots={parseScheduleString(workdaysSchedule ?? '')} onChange={handleWorkdaysScheduleChange} disabled={!canControl || !(workdaysScheduleEntry.controllable ?? true) || isPending} minTemp={tempMin} maxTemp={tempMax} />
      )}
      {holidaysScheduleEntry !== undefined && (
        <ClimateScheduleEditor label="Holidays" slots={parseScheduleString(holidaysSchedule ?? '')} onChange={handleHolidaysScheduleChange} disabled={!canControl || !(holidaysScheduleEntry.controllable ?? true) || isPending} minTemp={tempMin} maxTemp={tempMax} />
      )}
    </Stack>
  )
}

function hasAdvancedSettings(c: ClimateContext): boolean {
  return (
    c.ecoTemperatureEntry !== undefined ||
    c.awayPresetTemperatureEntry !== undefined ||
    c.boostTimeEntry !== undefined ||
    c.awayPresetDaysEntry !== undefined ||
    c.weekEntry !== undefined ||
    (!c.isSchedulePreset && (c.workdaysScheduleEntry !== undefined || c.holidaysScheduleEntry !== undefined))
  )
}

function renderAdvancedSettings(c: ClimateContext) {
  if (!(c.showExtraInfo && hasAdvancedSettings(c))) return null
  return (
    <Box data-testid="climate-advanced-settings" sx={{ pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
      <Typography variant="subtitle2" color="textSecondary" sx={{ fontWeight: 700, display: 'block', mb: 1.5, textTransform: 'uppercase', letterSpacing: 0.5 }}>
        Advanced settings
      </Typography>
      {renderAdvancedChips(c)}
      {renderAdvancedWeek(c)}
      {renderAdvancedSchedules(c)}
    </Box>
  )
}

function renderAirHandling(c: ClimateContext, airSelectorCount: number, airSelectors: React.ReactNode) {
  const { inDrawer, hasHumidity } = c
  if (!(inDrawer ? hasHumidity : hasHumidity || airSelectorCount > 0)) return null
  return (
    <Box data-testid="climate-air-handling" sx={inDrawer ? undefined : { pt: 2, borderTop: '1px solid', borderColor: 'divider' }}>
      {!inDrawer && (
        <Typography variant="subtitle2" color="textSecondary" sx={{ fontWeight: 700, display: 'block', mb: 1.5, textTransform: 'uppercase', letterSpacing: 0.5 }}>
          Air handling
        </Typography>
      )}
      <Stack spacing={2}>
        {renderHumidityBlock(c)}
        {!inDrawer && airSelectors}
      </Stack>
    </Box>
  )
}

function renderDrawerSettings(c: ClimateContext, airSelectorCount: number, airSelectors: React.ReactNode) {
  const { inDrawer, calibrationEntry } = c
  if (!(inDrawer && (airSelectorCount > 0 || calibrationEntry !== undefined))) return null
  return (
    <DrawerSettings count={airSelectorCount + (calibrationEntry !== undefined ? 1 : 0)}>
      {renderCalibrationEdit(c)}
      {airSelectors}
    </DrawerSettings>
  )
}

function renderSchedules(c: ClimateContext) {
  const { isSchedulePreset, showExtraInfo, workdaysSchedule, holidaysSchedule, handleWorkdaysScheduleChange, handleHolidaysScheduleChange, canControl, isPending, tempMin, tempMax } = c
  const hasWorkdays = workdaysSchedule !== null && workdaysSchedule !== undefined
  const hasHolidays = holidaysSchedule !== null && holidaysSchedule !== undefined
  if (!(isSchedulePreset && showExtraInfo && (hasWorkdays || hasHolidays))) return null
  return (
    <Box id="climate-schedules-section" sx={{ pt: 2 }}>
      <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 700, display: 'block', mb: 2, textTransform: 'uppercase', letterSpacing: 0.5 }}>Schedules</Typography>
      <Stack spacing={3}>
        {hasWorkdays && (
          <ClimateScheduleEditor label="Workdays" slots={parseScheduleString(workdaysSchedule)} onChange={handleWorkdaysScheduleChange} disabled={!canControl || isPending} minTemp={tempMin} maxTemp={tempMax} />
        )}
        {hasHolidays && (
          <ClimateScheduleEditor label="Holidays" slots={parseScheduleString(holidaysSchedule)} onChange={handleHolidaysScheduleChange} disabled={!canControl || isPending} minTemp={tempMin} maxTemp={tempMax} />
        )}
      </Stack>
    </Box>
  )
}

export function ClimateDeviceControl({
  device,
  canControl,
  compact = false,
  showExtraInfo = true,
}: ClimateDeviceControlProps) {
  const context = useClimateControl({ device, canControl, showExtraInfo })

  if (compact) return renderCompact(context)

  const airSelectorCount = airSelectorCountOf(context)
  const airSelectors = renderAirSelectors(context)

  return (
    <Stack spacing={4}>
      {renderStateLine(context)}
      {renderModes(context)}
      {renderSetpointAndPresets(context)}
      {renderSetpointBand(context)}
      {renderBatteryRow(context)}
      {renderAirHandling(context, airSelectorCount, airSelectors)}
      {renderDrawerSettings(context, airSelectorCount, airSelectors)}
      {renderAdvancedToggles(context)}
      {renderFooterRow(context)}
      {renderSchedules(context)}
      {renderAdvancedSettings(context)}
    </Stack>
  )
}
