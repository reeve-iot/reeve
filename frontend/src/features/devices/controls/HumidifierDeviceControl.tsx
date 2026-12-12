import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Switch from '@mui/material/Switch'
import Tooltip from '@mui/material/Tooltip'
import Chip from '@mui/material/Chip'
import Slider from '@mui/material/Slider'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import { useMutation } from '@tanstack/react-query'
import type { TypedHumidifierDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  toggleValue,
  numberValue,
  isControllable,
  textValue,
  formatCanonicalToken,
} from './capabilityRendering'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import { useServerSyncedState } from './useServerSyncedState'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalToggle,
  canonicalNumber,
  canonicalOpenEnum,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { formatNumber } from '../../../lib/formatNumber'

interface HumidifierDeviceControlProps {
  device: TypedHumidifierDevice
  canControl?: boolean
  compact?: boolean
}

const HumidifierCapabilityKeys = {
  isOn: 'humidifier.isOn',
  currentHumidity: 'humidifier.currentHumidity',
  targetHumidity: 'humidifier.targetHumidity',
  mode: 'humidifier.mode',
  deviceClass: 'humidifier.deviceClass',
  batteryLow: 'humidifier.batteryLow',
} as const

function readHumidifierView(device: TypedHumidifierDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)

  const isOnEntry = getCapability(model, HumidifierCapabilityKeys.isOn)
  const currentHumidityEntry = getCapability(model, HumidifierCapabilityKeys.currentHumidity)
  const targetHumidityEntry = getCapability(model, HumidifierCapabilityKeys.targetHumidity)
  const modeEntry = getCapability(model, HumidifierCapabilityKeys.mode)
  const deviceClassEntry = getCapability(model, HumidifierCapabilityKeys.deviceClass)
  const batteryLowEntry = getCapability(model, HumidifierCapabilityKeys.batteryLow)

  const currentHumidity = numberValue(currentHumidityEntry)
  const targetHumidity = numberValue(targetHumidityEntry)
  const availableModes = modeEntry?.allowedTokens ?? null
  const deviceClass = deviceClassEntry?.value?.kind === CapabilityKind.Enum ? deviceClassEntry.value.text : null
  const batteryLow = toggleValue(batteryLowEntry)

  return {
    currentHumidityEntry,
    targetHumidityEntry,
    modeEntry,
    isOn: toggleValue(isOnEntry) ?? false,
    currentHumidity,
    targetHumidity,
    mode: textValue(modeEntry),
    availableModes,
    deviceClass,
    showCurrentHumidity: currentHumidityEntry !== undefined,
    showTargetHumidity: targetHumidityEntry !== undefined && (targetHumidityEntry?.controllable ?? false),
    showMode: modeEntry !== undefined && availableModes && availableModes.length > 0,
    showDeviceClass: deviceClassEntry !== undefined && deviceClass !== null,
    showBatteryLow: batteryLowEntry !== undefined && batteryLow === true,
    targetMin: targetHumidityEntry?.min ?? 0,
    targetMax: targetHumidityEntry?.max ?? 100,
    canTogglePower: isControllable(canControl, isOnEntry),
    canSetTargetHumidity: canControl && (targetHumidityEntry?.controllable ?? false),
    canSetMode: canControl && (modeEntry?.controllable ?? false),
  }
}

type HumidifierView = ReturnType<typeof readHumidifierView>

type HumidifierMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createHumidifierHandlers(view: HumidifierView, mutation: HumidifierMutation) {
  const { canTogglePower, canSetTargetHumidity, canSetMode, isOn } = view
  return {
    handleTogglePower() {
      if (!canTogglePower) return
      mutation.mutate([canonicalToggle(HumidifierCapabilityKeys.isOn, !isOn)])
    },
    handleTargetHumidityCommit(_: Event | React.SyntheticEvent, value: number | number[]) {
      if (!canSetTargetHumidity) return
      const v = Array.isArray(value) ? value[0] : value
      mutation.mutate([canonicalNumber(HumidifierCapabilityKeys.targetHumidity, v)])
    },
    handleModeChange(value: string) {
      if (!canSetMode) return
      mutation.mutate([canonicalOpenEnum(HumidifierCapabilityKeys.mode, value)])
    },
  }
}

function useHumidifierControl(device: TypedHumidifierDevice, canControl: boolean) {
  const { id: deviceId } = device

  const view = readHumidifierView(device, canControl)

  const [targetHumidityDraft, setTargetHumidityDraft] = useServerSyncedState(view.targetHumidity, view.targetMin)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Humidifier, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  return {
    ...view,
    ...createHumidifierHandlers(view, canonicalCommandMutation),
    isCommandPending: canonicalCommandMutation.isPending,
    targetHumidityDraft,
    setTargetHumidityDraft,
  }
}

type HumidifierContext = ReturnType<typeof useHumidifierControl>

function renderCompact(c: HumidifierContext) {
  const { currentHumidity, isOn } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Box sx={{ color: isOn ? 'primary.main' : 'text.disabled', opacity: isOn ? 1 : 0.5, display: 'flex' }}>
        {getCategoryIcon('Humidifier', { fontSize: 'small' })}
      </Box>
      <Typography variant="body2" color={isOn ? 'textPrimary' : 'textDisabled'}>
        {isOn
          ? currentHumidity !== null
            ? formatNumber(currentHumidity, 'percent')
            : 'On'
          : 'Off'}
      </Typography>
    </Box>
  )
}

function renderHeader(c: HumidifierContext) {
  const { canTogglePower, currentHumidity, handleTogglePower, isCommandPending, isOn, mode, showBatteryLow, showCurrentHumidity } = c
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
          {getCategoryIcon('Humidifier', { sx: { fontSize: '1.5rem' } })}
        </Box>
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            {isOn ? 'Running' : 'Stopped'}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {currentHumidity !== null && showCurrentHumidity
              ? `${formatNumber(currentHumidity, 'percent')} humidity`
              : mode
                ? formatOpenEnumLabel(mode)
                : 'No data'}
          </Typography>
        </Box>
      </Stack>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        {showBatteryLow && (
          <Chip label="Battery low" size="small" color="warning" variant="outlined" />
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

function renderDeviceClass(c: HumidifierContext) {
  const { deviceClass, showDeviceClass } = c
  if (!showDeviceClass) return null
  return (
    <Box>
      <Chip
        label={formatCanonicalToken(deviceClass!)}
        size="small"
        variant="outlined"
        color="info"
      />
    </Box>
  )
}

function renderCurrentHumidity(c: HumidifierContext) {
  const { currentHumidity, currentHumidityEntry, showCurrentHumidity } = c
  if (!(showCurrentHumidity && currentHumidity !== null)) return null
  return (
    <Box>
      <Typography variant="body2" sx={{ fontWeight: 600, mb: 0.5 }}>
        {currentHumidityEntry?.label ?? 'Current humidity'}
      </Typography>
      <Chip
        label={formatNumber(currentHumidity, 'percent')}
        size="small"
        variant="outlined"
        data-testid="current-humidity-badge"
      />
    </Box>
  )
}

function renderTargetHumidity(c: HumidifierContext) {
  const { canSetTargetHumidity, handleTargetHumidityCommit, isCommandPending, setTargetHumidityDraft, showTargetHumidity, targetHumidity, targetHumidityDraft, targetHumidityEntry, targetMax, targetMin } = c
  if (!showTargetHumidity) return null
  return (
    <Box sx={{ px: 1 }}>
      <Typography variant="body2" sx={{ fontWeight: 600, mb: 1 }}>
        {targetHumidityEntry?.label ?? 'Target humidity'}{' '}
        {targetHumidity !== null ? `— ${formatNumber(targetHumidity, 'percent')}` : ''}
      </Typography>
      <Slider
        value={targetHumidityDraft}
        min={targetMin}
        max={targetMax}
        step={1}
        onChange={(_, v) => setTargetHumidityDraft(v as number)}
        onChangeCommitted={handleTargetHumidityCommit}
        disabled={!canSetTargetHumidity || isCommandPending}
        valueLabelDisplay="auto"
        valueLabelFormat={(v) => formatNumber(v, 'percent')}
        aria-label={targetHumidityEntry?.label ?? 'Target humidity'}
        data-testid="target-humidity-slider"
      />
    </Box>
  )
}

function renderMode(c: HumidifierContext) {
  const { availableModes, canSetMode, handleModeChange, isCommandPending, isOn, mode, modeEntry, showMode } = c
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
        disabled={!canSetMode || !isOn || isCommandPending}
        data-testid="humidifier-mode-select"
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

export function HumidifierDeviceControl({
  device,
  canControl = false,
  compact = false,
}: HumidifierDeviceControlProps) {
  const context = useHumidifierControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      {renderHeader(context)}

      {renderDeviceClass(context)}

      {renderCurrentHumidity(context)}

      {renderTargetHumidity(context)}

      {renderMode(context)}
    </Stack>
  )
}
