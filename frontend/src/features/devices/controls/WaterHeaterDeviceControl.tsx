import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Switch from '@mui/material/Switch'
import Tooltip from '@mui/material/Tooltip'
import Chip from '@mui/material/Chip'
import Slider from '@mui/material/Slider'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import FormControlLabel from '@mui/material/FormControlLabel'
import { useMutation } from '@tanstack/react-query'
import type { TypedWaterHeaterDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  toggleValue,
  numberValue,
  isControllable,
  textValue,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import { useServerSyncedState } from './useServerSyncedState'
import {
  CanonicalDeviceType,
  canonicalToggle,
  canonicalNumber,
  canonicalOpenEnum,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { formatNumber } from '../../../lib/formatNumber'
import { formatRemainingTime } from './applianceState'

interface WaterHeaterDeviceControlProps {
  device: TypedWaterHeaterDevice
  canControl?: boolean
  compact?: boolean
}

const WaterHeaterCapabilityKeys = {
  isOn: 'waterheater.isOn',
  currentTemperature: 'waterheater.currentTemperature',
  targetTemperature: 'waterheater.targetTemperature',
  mode: 'waterheater.mode',
  awayMode: 'waterheater.awayMode',
  boost: 'waterheater.boost',
  boostDuration: 'waterheater.boostDuration',
} as const

function readWaterHeaterView(device: TypedWaterHeaterDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)

  const isOnEntry = getCapability(model, WaterHeaterCapabilityKeys.isOn)
  const currentTempEntry = getCapability(model, WaterHeaterCapabilityKeys.currentTemperature)
  const targetTempEntry = getCapability(model, WaterHeaterCapabilityKeys.targetTemperature)
  const modeEntry = getCapability(model, WaterHeaterCapabilityKeys.mode)
  const awayModeEntry = getCapability(model, WaterHeaterCapabilityKeys.awayMode)

  const boostEntry = getCapability(model, WaterHeaterCapabilityKeys.boost)
  const boostDurationEntry = getCapability(model, WaterHeaterCapabilityKeys.boostDuration)
  const boostDurationMin = boostDurationEntry?.min ?? 60
  const boostDurationMax = boostDurationEntry?.max ?? 86400

  const availableModes = modeEntry?.allowedTokens ?? null

  return {
    currentTempEntry,
    targetTempEntry,
    modeEntry,
    awayModeEntry,
    isOn: toggleValue(isOnEntry) ?? false,
    currentTemperature: numberValue(currentTempEntry),
    targetTemperature: numberValue(targetTempEntry),
    mode: textValue(modeEntry),
    availableModes,
    awayMode: toggleValue(awayModeEntry),
    showCurrentTemp: currentTempEntry !== undefined,
    showTargetTemp: targetTempEntry !== undefined && (targetTempEntry?.controllable ?? false),
    showMode: modeEntry !== undefined && availableModes && availableModes.length > 0,
    showAwayMode: awayModeEntry !== undefined,
    boostEntry,
    boostDurationEntry,
    boost: toggleValue(boostEntry) ?? false,
    boostDuration: numberValue(boostDurationEntry),
    boostDurationMin,
    boostDurationMax,
    boostDurationStep: boostDurationEntry?.step ?? 60,
    showBoost: boostEntry !== undefined && boostDurationEntry !== undefined,
    canBoost: canControl && (boostEntry?.controllable ?? false),
    canSetBoostDuration: canControl && (boostDurationEntry?.controllable ?? false),
    targetMin: targetTempEntry?.min ?? 30,
    targetMax: targetTempEntry?.max ?? 80,
    targetStep: targetTempEntry?.step ?? 0.5,
    canTogglePower: isControllable(canControl, isOnEntry),
    canSetTargetTemp: canControl && (targetTempEntry?.controllable ?? false),
    canSetMode: canControl && (modeEntry?.controllable ?? false),
    canSetAwayMode: canControl && (awayModeEntry?.controllable ?? false),
  }
}

type WaterHeaterView = ReturnType<typeof readWaterHeaterView>

type WaterHeaterMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createWaterHeaterHandlers(view: WaterHeaterView, mutation: WaterHeaterMutation) {
  const { canTogglePower, canSetTargetTemp, canSetMode, canSetAwayMode, isOn } = view
  return {
    handleTogglePower() {
      if (!canTogglePower) return
      mutation.mutate([canonicalToggle(WaterHeaterCapabilityKeys.isOn, !isOn)])
    },
    handleTargetTempCommit(_: Event | React.SyntheticEvent, value: number | number[]) {
      if (!canSetTargetTemp) return
      const v = Array.isArray(value) ? value[0] : value
      mutation.mutate([canonicalNumber(WaterHeaterCapabilityKeys.targetTemperature, v)])
    },
    handleModeChange(value: string) {
      if (!canSetMode) return
      mutation.mutate([canonicalOpenEnum(WaterHeaterCapabilityKeys.mode, value)])
    },
    handleBoostChange(checked: boolean) {
      if (!view.canBoost) return
      const duration = view.boostDuration ?? view.boostDurationMin
      const boostCommand = canonicalToggle(WaterHeaterCapabilityKeys.boost, checked)
      mutation.mutate(
        checked
          ? [canonicalNumber(WaterHeaterCapabilityKeys.boostDuration, duration), boostCommand]
          : [boostCommand],
      )
    },
    handleBoostDurationCommit(_: Event | React.SyntheticEvent, value: number | number[]) {
      if (!view.canSetBoostDuration) return
      mutation.mutate([canonicalNumber(WaterHeaterCapabilityKeys.boostDuration, Array.isArray(value) ? value[0] : value)])
    },
    handleAwayModeChange(checked: boolean) {
      if (!canSetAwayMode) return
      mutation.mutate([canonicalToggle(WaterHeaterCapabilityKeys.awayMode, checked)])
    },
  }
}

function useWaterHeaterControl(device: TypedWaterHeaterDevice, canControl: boolean) {
  const { id: deviceId } = device

  const view = readWaterHeaterView(device, canControl)

  const [targetTempDraft, setTargetTempDraft] = useServerSyncedState(view.targetTemperature, view.targetMin)
  const [boostDurationDraft, setBoostDurationDraft] = useServerSyncedState(view.boostDuration, view.boostDurationMin)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.WaterHeater, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  return {
    ...view,
    ...createWaterHeaterHandlers(view, canonicalCommandMutation),
    isCommandPending: canonicalCommandMutation.isPending,
    targetTempDraft,
    setTargetTempDraft,
    boostDurationDraft,
    setBoostDurationDraft,
  }
}

type WaterHeaterContext = ReturnType<typeof useWaterHeaterControl>

function waterHeaterSubtitle(c: WaterHeaterContext): string {
  const { mode, currentTemperature, showCurrentTemp } = c
  if (mode) return formatOpenEnumLabel(mode)
  return currentTemperature !== null && showCurrentTemp ? `${formatNumber(currentTemperature, 'celsius')}` : 'No data'
}

function renderCompact(c: WaterHeaterContext) {
  const { currentTemperature, isOn } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Box sx={{ color: isOn ? 'primary.main' : 'text.disabled', opacity: isOn ? 1 : 0.5, display: 'flex' }}>
        {getCategoryIcon('WaterHeater', { fontSize: 'small' })}
      </Box>
      <Typography variant="body2" color={isOn ? 'textPrimary' : 'textDisabled'}>
        {isOn
          ? currentTemperature !== null
            ? `${formatNumber(currentTemperature, 'celsius')}`
            : 'On'
          : 'Off'}
      </Typography>
    </Box>
  )
}

function renderHeader(c: WaterHeaterContext) {
  const { awayMode, canTogglePower, handleTogglePower, isCommandPending, isOn } = c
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
            transition: 'all 0.3s ease',
          }}
        >
          {getCategoryIcon('WaterHeater', { sx: { fontSize: '1.5rem' } })}
        </Box>
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            {isOn ? 'Heating' : 'Off'}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {waterHeaterSubtitle(c)}
          </Typography>
        </Box>
      </Stack>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        {awayMode === true && (
          <Chip label="Away" size="small" color="info" variant="outlined" />
        )}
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
    </Stack>
  )
}

function renderCurrentTemperature(c: WaterHeaterContext) {
  const { currentTempEntry, currentTemperature, showCurrentTemp } = c
  if (!(showCurrentTemp && currentTemperature !== null)) return null
  return (
    <Box>
      <Typography variant="body2" sx={{ fontWeight: 600, mb: 0.5 }}>
        {currentTempEntry?.label ?? 'Current temperature'}
      </Typography>
      <Chip
        label={`${formatNumber(currentTemperature, 'celsius')}`}
        size="small"
        variant="outlined"
        data-testid="current-temperature-badge"
      />
    </Box>
  )
}

function renderTargetTemperature(c: WaterHeaterContext) {
  const { canSetTargetTemp, handleTargetTempCommit, isCommandPending, setTargetTempDraft, showTargetTemp, targetMax, targetMin, targetStep, targetTempDraft, targetTempEntry, targetTemperature } = c
  if (!showTargetTemp) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="body2" sx={{ fontWeight: 600, mb: 1 }}>
        {targetTempEntry?.label ?? 'Target temperature'}{' '}
        {targetTemperature !== null ? `— ${formatNumber(targetTemperature, 'celsius')}` : ''}
      </Typography>
      <Slider
        value={targetTempDraft}
        min={targetMin}
        max={targetMax}
        step={targetStep}
        onChange={(_, v) => setTargetTempDraft(v as number)}
        onChangeCommitted={handleTargetTempCommit}
        disabled={!canSetTargetTemp || isCommandPending}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => `${formatNumber(v, 'celsius')}`}
        aria-label={targetTempEntry?.label ?? 'Target temperature'}
        data-testid="target-temperature-slider"
      />
    </Box>
  )
}

function renderMode(c: WaterHeaterContext) {
  const { availableModes, canSetMode, handleModeChange, isCommandPending, mode, modeEntry, showMode } = c
  if (!showMode) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block', mb: 0.5 }}>
        {modeEntry?.label ?? 'Mode'}
      </Typography>
      <TextField
        select
        fullWidth
        size="small"
        value={mode ?? ''}
        onChange={(e) => handleModeChange(e.target.value)}
        disabled={!canSetMode || isCommandPending}
        data-testid="waterheater-mode-select"
      >
        <MenuItem value="">
          <em>None</em>
        </MenuItem>
        {availableModes!.map((m) => (
          <MenuItem key={m} value={m}>
            {formatOpenEnumLabel(m)}
          </MenuItem>
        ))}
      </TextField>
    </Box>
  )
}

function renderBoost(c: WaterHeaterContext) {
  const {
    boost,
    boostDurationDraft,
    boostDurationEntry,
    boostDurationMax,
    boostDurationMin,
    boostDurationStep,
    boostEntry,
    canBoost,
    canSetBoostDuration,
    handleBoostChange,
    handleBoostDurationCommit,
    isCommandPending,
    setBoostDurationDraft,
    showBoost,
  } = c
  if (!showBoost) return null
  const durationLabel = boostDurationEntry?.label ?? 'Boost duration'
  return (
    <Box sx={{ px: 1 }}>
      <FormControlLabel
        control={
          <Switch
            checked={boost}
            onChange={(e) => handleBoostChange(e.target.checked)}
            disabled={!canBoost || isCommandPending}
            slotProps={{ input: { 'aria-label': boostEntry?.label ?? 'Boost', role: 'switch' } }}
            data-testid="waterheater-boost-switch"
          />
        }
        label={boostEntry?.label ?? 'Boost'}
      />
      <Typography variant="body2" sx={{ fontWeight: 600, mt: 1 }}>
        {`${durationLabel} — ${formatRemainingTime(boostDurationDraft)}`}
      </Typography>
      <Slider
        value={boostDurationDraft}
        min={boostDurationMin}
        max={boostDurationMax}
        step={boostDurationStep}
        onChange={(_, v) => setBoostDurationDraft(v as number)}
        onChangeCommitted={handleBoostDurationCommit}
        disabled={!canSetBoostDuration || isCommandPending}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => formatRemainingTime(v)}
        aria-label={durationLabel}
        data-testid="waterheater-boost-duration-slider"
      />
    </Box>
  )
}

function renderAwayMode(c: WaterHeaterContext) {
  const { awayMode, awayModeEntry, canSetAwayMode, handleAwayModeChange, isCommandPending, showAwayMode } = c
  if (!showAwayMode) return null
  return (
    <Box sx={{ px: 1 }}>
      <FormControlLabel
        control={
          <Switch
            checked={awayMode ?? false}
            onChange={(e) => handleAwayModeChange(e.target.checked)}
            disabled={!canSetAwayMode || isCommandPending}
            slotProps={{ input: { 'aria-label': 'Away mode', role: 'switch' } }}
            data-testid="waterheater-away-switch"
          />
        }
        label={awayModeEntry?.label ?? 'Away mode'}
      />
    </Box>
  )
}

export function WaterHeaterDeviceControl({
  device,
  canControl = false,
  compact = false,
}: WaterHeaterDeviceControlProps) {
  const context = useWaterHeaterControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      {renderHeader(context)}

      {renderCurrentTemperature(context)}

      {renderTargetTemperature(context)}

      {renderMode(context)}

      {renderBoost(context)}

      {renderAwayMode(context)}
    </Stack>
  )
}
