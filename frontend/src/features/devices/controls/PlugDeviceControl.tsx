import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { ChannelRenameButton } from '../components/ChannelRenameButton'
import { useMutation } from '@tanstack/react-query'
import type { TypedOutletDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  getCanonicalChannels,
  describeChannelLabels,
  numberValue,
  formatCanonicalUnit,
  formatCanonicalNumber,
} from './capabilityRendering'
import {
  CanonicalDeviceType,
  canonicalEnum,
  canonicalOpenEnum,
  canonicalToggle,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { getCategoryIcon } from '../deviceCategory'
import { ChildLockControl, EnumSelectControl, ToggleConfigControl } from './ConfigCapabilityControls'
import { DrawerSettings } from './DrawerSettings'
import { ON_LABEL, OFF_LABEL } from '../basic/deviceStateWords'
import { useDrawerPresentation } from './drawerPresentation'
import { useCommandErrorMeta } from './commandErrorCopy'
import { useEnergyUsedToday } from './useEnergyUsedToday'
import { isEnergyCounter } from './capabilityRendering'
import { formatNumber } from '../../../lib/formatNumber'
import { toneKnob } from '../../ui/tone'

interface PlugDeviceControlProps {
  device: TypedOutletDevice
  canControl: boolean
  compact?: boolean
  showExtraInfo?: boolean
}

const OutletCapabilityKeys = {
  channels: 'outlet.channels',
  power: 'outlet.power.power',
  energy: 'outlet.power.energy',
  voltage: 'outlet.power.voltage',
  current: 'outlet.power.current',
  backlight: 'outlet.backlight',
  powerOnBehavior: 'outlet.powerOnBehavior',
  childLock: 'outlet.childLock',
  indicatorMode: 'outlet.indicatorMode',
} as const

export function PlugDeviceControl({
  device,
  canControl,
  compact = false,
  showExtraInfo = true,
}: PlugDeviceControlProps) {
  const { id: deviceId } = device
  const inDrawer = useDrawerPresentation() !== null

  const model = buildCapabilityModel(device)

  const channelsEntry = getCapability(model, OutletCapabilityKeys.channels)
  const powerEntry = getCapability(model, OutletCapabilityKeys.power)
  const energyEntry = getCapability(model, OutletCapabilityKeys.energy)
  const voltageEntry = getCapability(model, OutletCapabilityKeys.voltage)
  const currentEntry = getCapability(model, OutletCapabilityKeys.current)

  const rawChannels = getCanonicalChannels(channelsEntry, device.canonicalState)
  const channelLabels = describeChannelLabels(rawChannels)
  const channels = rawChannels.map((channel, position) => ({ ...channel, label: channelLabels[position].label, isFallback: channelLabels[position].isFallback }))

  const backlightEntry = getCapability(model, OutletCapabilityKeys.backlight)
  const powerOnEntry = getCapability(model, OutletCapabilityKeys.powerOnBehavior)
  const childLockEntry = getCapability(model, OutletCapabilityKeys.childLock)
  const indicatorModeEntry = getCapability(model, OutletCapabilityKeys.indicatorMode)
  const configCount = [backlightEntry, powerOnEntry, childLockEntry, indicatorModeEntry].filter((entry) => entry !== undefined).length
  const hasConfigCapability = configCount > 0

  const power = numberValue(powerEntry)
  const energy = numberValue(energyEntry)
  const voltage = numberValue(voltageEntry)
  const current = numberValue(currentEntry)

  const showPower = powerEntry !== undefined
  const showEnergy = energyEntry !== undefined
  const showVoltage = voltageEntry !== undefined
  const showCurrent = currentEntry !== undefined

  const powerUnit = formatCanonicalUnit(powerEntry?.unit) || 'W'

  const showChannels = channelsEntry !== undefined
  const hasAnyMetric = showPower && power !== null || showEnergy && energy !== null || showVoltage && voltage !== null || showCurrent && current !== null

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, {
        deviceType: CanonicalDeviceType.Outlet,
        values,
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const energyIsCounter = energyEntry !== undefined && isEnergyCounter(energyEntry)
  const energyToday = useEnergyUsedToday(commands.logicalDeviceId ?? deviceId, inDrawer && energyEntry !== undefined && energyIsCounter ? [energyEntry] : [])
  const energyTile = inDrawer && energyIsCounter
    ? energyToday !== null && { testId: 'metric-energy', value: formatCanonicalNumber(energyToday, 'watt_hour'), label: 'Today' }
    : showEnergy && energy !== null && { testId: 'metric-energy', value: formatCanonicalNumber(energy, energyEntry?.unit), label: energyEntry?.label ?? 'Energy' }

  function handleChannelToggle(channelIndex: number, currentValue: boolean) {
    if (!canControl) return
    canonicalCommandMutation.mutate([canonicalToggle(`${OutletCapabilityKeys.channels}[${channelIndex}].isOn`, !currentValue)])
  }

  function handleBacklightToggle(currentValue: boolean) {
    if (!canControl) return
    canonicalCommandMutation.mutate([canonicalToggle(OutletCapabilityKeys.backlight, !currentValue)])
  }

  function handlePowerOnBehaviorChange(token: string) {
    if (!canControl) return
    canonicalCommandMutation.mutate([canonicalEnum(OutletCapabilityKeys.powerOnBehavior, token)])
  }

  function handleChildLockChange(token: string) {
    if (!canControl) return
    canonicalCommandMutation.mutate([canonicalEnum(OutletCapabilityKeys.childLock, token)])
  }

  function handleIndicatorModeChange(option: string) {
    if (!canControl) return
    canonicalCommandMutation.mutate([canonicalOpenEnum(OutletCapabilityKeys.indicatorMode, option)])
  }

  const allMetricTiles = [
    showPower && power !== null && { testId: 'metric-power', value: formatNumber(power, powerUnit), label: powerEntry?.label ?? 'Power' },
    showVoltage && voltage !== null && { testId: 'metric-voltage', value: formatCanonicalNumber(voltage, voltageEntry?.unit), label: voltageEntry?.label ?? 'Voltage' },
    showCurrent && current !== null && { testId: 'metric-current', value: formatCanonicalNumber(current, currentEntry?.unit), label: currentEntry?.label ?? 'Current' },
    energyTile,
  ].filter((tile) => tile !== false)
  const drawerOrder = ['metric-power', 'metric-energy', 'metric-voltage', 'metric-current']
  const metricTiles = inDrawer
    ? [...allMetricTiles].sort((a, b) => drawerOrder.indexOf(a.testId) - drawerOrder.indexOf(b.testId)).slice(0, 3)
    : allMetricTiles

  if (compact) {
    if (!showChannels || channels.length === 0) {
      return (
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          {getCategoryIcon('Outlet', { sx: { fontSize: '1rem', color: 'text.secondary' } })}
          {showPower && power !== null && (
            <Typography variant="caption" color="textSecondary">{formatNumber(power, powerUnit)}</Typography>
          )}
        </Box>
      )
    }

    return (
      <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1, alignItems: 'center' }}>
        {channels.map((channel) => (
          <Box key={channel.index} sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
            <Box
              sx={{
                width: 32,
                height: 18,
                borderRadius: 9,
                bgcolor: channel.isOn ? 'success.main' : 'action.disabled',
                cursor: canControl && channel.controllable ? 'pointer' : 'default',
                transition: 'background-color 0.2s',
                display: 'flex',
                alignItems: 'center',
                px: 0.5,
              }}
              onClick={() => { if (channel.controllable) handleChannelToggle(channel.index, channel.isOn) }}
            >
              <Box
                sx={{
                  width: 12,
                  height: 12,
                  borderRadius: '50%',
                  bgcolor: channel.isOn ? toneKnob('success') : 'white',
                  ml: channel.isOn ? 'auto' : 0,
                  transition: 'margin 0.2s',
                }}
              />
            </Box>
            {channel.isFallback && channels.length === 1 ? null : (
              <Typography variant="caption" color="textSecondary">{channel.label}</Typography>
            )}
          </Box>
        ))}
        {showPower && power !== null && (
          <Typography variant="caption" color="textSecondary">{formatNumber(power, powerUnit)}</Typography>
        )}
      </Box>
    )
  }

  return (
    <Stack spacing={2}>
      {showChannels && channels.length > 0 ? (
        <Stack spacing={1.5}>
          {channels.map((channel) => {
            const nameOnly = channel.isFallback && channels.length === 1
            return (
            <Box
              key={channel.index}
              sx={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                p: 2,
                borderRadius: 2,
                bgcolor: channel.isOn ? 'rgba(102, 187, 106, 0.08)' : 'surface.inset',
                border: '1px solid',
                borderColor: channel.isOn ? 'rgba(102, 187, 106, 0.3)' : 'divider',
                transition: 'all 0.2s',
              }}
            >
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 2, minWidth: 0 }}>
                <Box
                  sx={{
                    width: 52,
                    flexShrink: 0,
                    height: 52,
                    borderRadius: 2,
                    bgcolor: channel.isOn ? 'success.main' : 'divider',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    transition: 'background-color 0.2s',
                  }}
                >
                  {getCategoryIcon('Outlet', { sx: { fontSize: '1.5rem', color: channel.isOn ? 'success.contrastText' : 'text.disabled' } })}
                </Box>
                <Box sx={{ minWidth: 0 }}>
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, minWidth: 0 }}>
                    <Typography
                      noWrap
                      title={nameOnly ? (device.friendlyName ?? 'Power') : channel.label}
                      variant={nameOnly && inDrawer ? 'h5' : 'body1'}
                      sx={{ fontWeight: 700 }}
                      data-testid={nameOnly && inDrawer ? 'device-state-text' : undefined}
                    >
                      {nameOnly ? (inDrawer ? (channel.isOn ? 'On' : 'Off') : (device.friendlyName ?? 'Power')) : channel.label}
                    </Typography>
                    {channel.isFallback && channels.length === 1 ? null : (
                      <ChannelRenameButton
                        deviceId={deviceId}
                        channelKey={`${OutletCapabilityKeys.channels}[${channel.index}].isOn`}
                        currentName={channel.label}
                        isFallback={channel.isFallback}
                      />
                    )}
                  </Box>
                  {nameOnly && inDrawer ? (
                    channel.isOn && showPower && power !== null && (
                      <Typography variant="caption" color="successText">
                        {`Drawing ${formatNumber(power, powerUnit)} right now`}
                      </Typography>
                    )
                  ) : (
                    <Typography variant="caption" color={channel.isOn ? 'successText' : 'textSecondary'}>
                      {channel.isOn ? ON_LABEL : OFF_LABEL}
                      {channel.isOn && showPower && power !== null && channels.length === 1 ? ` · ${formatNumber(power, powerUnit)}` : ''}
                    </Typography>
                  )}
                </Box>
              </Box>
              <Switch
                checked={channel.isOn}
                onChange={() => { handleChannelToggle(channel.index, channel.isOn) }}
                disabled={!canControl || !channel.controllable || canonicalCommandMutation.isPending}
                color="success"
                slotProps={{
                  input: {
                    'aria-label': channel.isFallback && channels.length === 1
                      ? `Toggle ${device.friendlyName ?? 'Power'}`
                      : `Toggle ${channel.label}`,
                  }
                }}
              />
            </Box>
            )
          })}
        </Stack>
      ) : (
        <Typography variant="body2" color="textSecondary">No power control available.</Typography>
      )}

      {(showExtraInfo || inDrawer) && hasAnyMetric && metricTiles.length > 0 && (
        <Box
          sx={
            inDrawer
              ?
                { display: 'grid', gridTemplateColumns: `repeat(${metricTiles.length}, minmax(0, 1fr))`, gap: 1 }
              : {
                  display: 'flex',
                  flexWrap: 'wrap',
                  gap: 1,
                  '& > *': { flex: '1 1 auto', minWidth: 100 },
                }
          }
        >
          {metricTiles.map((tile) => (
            <Box key={tile.testId} data-testid={tile.testId} sx={{ py: inDrawer ? 1 : 1.5, px: inDrawer ? 0.5 : 1.5, borderRadius: 2, bgcolor: 'surface.inset', border: '1px solid', borderColor: 'divider', textAlign: 'center' }}>
              <Typography variant={inDrawer ? 'subtitle1' : 'h6'} sx={{ fontWeight: 700, ...(inDrawer && { whiteSpace: 'nowrap', fontSize: { xs: '0.8rem', sm: '1rem' } }) }} color="textPrimary">{tile.value}</Typography>
              <Typography variant="caption" color="textSecondary">{tile.label}</Typography>
            </Box>
          ))}
        </Box>
      )}

      {hasConfigCapability && (
        <DrawerSettings count={configCount}>
          <Stack spacing={1.5}>
            <ToggleConfigControl
              entry={backlightEntry}
              canControl={canControl}
              onToggle={handleBacklightToggle}
              fallbackLabel="Backlight"
              testId="outlet-backlight-toggle"
            />
            <EnumSelectControl
              entry={powerOnEntry}
              canControl={canControl}
              onChange={handlePowerOnBehaviorChange}
              fallbackLabel="Power on behavior"
              testId="outlet-power-on-behavior-select"
            />
            <ChildLockControl
              entry={childLockEntry}
              canControl={canControl}
              onChange={handleChildLockChange}
              testId="outlet-child-lock-toggle"
            />
            <EnumSelectControl
              entry={indicatorModeEntry}
              canControl={canControl}
              onChange={handleIndicatorModeChange}
              fallbackLabel="Indicator mode"
              testId="outlet-indicator-mode-select"
            />
          </Stack>
        </DrawerSettings>
      )}
    </Stack>
  )
}
