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
  buildChannelMemberViews,
  describeChannelLabels,
  numberValue,
  formatCanonicalUnit,
  formatCanonicalNumber,
  isEnergyCounter,
} from './capabilityRendering'
import {
  CanonicalDeviceType,
  canonicalEnum,
  canonicalOpenEnum,
  canonicalToggle,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { getCategoryIcon } from '../deviceCategory'
import { ChannelMemberControl } from './ChannelMemberControl'
import { IS_ON_MEMBER } from './channelMembers'
import { ChildLockControl, EnumSelectControl, ToggleConfigControl } from './ConfigCapabilityControls'
import { DrawerSettings } from './DrawerSettings'
import { ON_LABEL, OFF_LABEL } from '../basic/deviceStateWords'
import { useDrawerPresentation } from './drawerPresentation'
import { useCommandErrorMeta } from './commandErrorCopy'
import { useEnergyUsedToday } from './useEnergyUsedToday'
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

function readPlugView(device: TypedOutletDevice) {
  const model = buildCapabilityModel(device)

  const channelsEntry = getCapability(model, OutletCapabilityKeys.channels)
  const powerEntry = getCapability(model, OutletCapabilityKeys.power)
  const energyEntry = getCapability(model, OutletCapabilityKeys.energy)
  const voltageEntry = getCapability(model, OutletCapabilityKeys.voltage)
  const currentEntry = getCapability(model, OutletCapabilityKeys.current)

  const rawChannels = getCanonicalChannels(channelsEntry, device.canonicalState)
  const channelLabels = describeChannelLabels(rawChannels)
  const memberViews = buildChannelMemberViews(channelsEntry, device.canonicalState)
  const channels = rawChannels.map((channel, position) => ({
    ...channel,
    label: channelLabels[position].label,
    isFallback: channelLabels[position].isFallback,
    extraMembers: [...(memberViews.find((view) => view.number === channel.index)?.members ?? [])]
      .filter(([member]) => member !== IS_ON_MEMBER),
  }))

  const backlightEntry = getCapability(model, OutletCapabilityKeys.backlight)
  const powerOnEntry = getCapability(model, OutletCapabilityKeys.powerOnBehavior)
  const childLockEntry = getCapability(model, OutletCapabilityKeys.childLock)
  const indicatorModeEntry = getCapability(model, OutletCapabilityKeys.indicatorMode)
  const configCount = [backlightEntry, powerOnEntry, childLockEntry, indicatorModeEntry].filter((entry) => entry !== undefined).length

  const power = numberValue(powerEntry)
  const energy = numberValue(energyEntry)
  const voltage = numberValue(voltageEntry)
  const current = numberValue(currentEntry)

  const showPower = powerEntry !== undefined
  const showEnergy = energyEntry !== undefined
  const showVoltage = voltageEntry !== undefined
  const showCurrent = currentEntry !== undefined

  return {
    powerEntry,
    energyEntry,
    voltageEntry,
    currentEntry,
    backlightEntry,
    powerOnEntry,
    childLockEntry,
    indicatorModeEntry,
    channels,
    configCount,
    hasConfigCapability: configCount > 0,
    power,
    energy,
    voltage,
    current,
    showPower,
    showEnergy,
    powerUnit: formatCanonicalUnit(powerEntry?.unit) || 'W',
    showChannels: channelsEntry !== undefined,
    hasAnyMetric: showPower && power !== null || showEnergy && energy !== null || showVoltage && voltage !== null || showCurrent && current !== null,
    showVoltage,
    showCurrent,
  }
}

type PlugView = ReturnType<typeof readPlugView>

function buildEnergyTile(view: PlugView, energyToday: number | null, inDrawer: boolean, energyIsCounter: boolean) {
  const { showEnergy, energy, energyEntry } = view
  return inDrawer && energyIsCounter
    ? energyToday !== null && { testId: 'metric-energy', value: formatCanonicalNumber(energyToday, 'watt_hour'), label: 'Today' }
    : showEnergy && energy !== null && { testId: 'metric-energy', value: formatCanonicalNumber(energy, energyEntry?.unit), label: energyEntry?.label ?? 'Energy' }
}

function buildMetricTiles(view: PlugView, energyTile: ReturnType<typeof buildEnergyTile>, inDrawer: boolean) {
  const { showPower, power, powerUnit, powerEntry, showVoltage, voltage, voltageEntry, showCurrent, current, currentEntry } = view
  const allMetricTiles = [
    showPower && power !== null && { testId: 'metric-power', value: formatNumber(power, powerUnit), label: powerEntry?.label ?? 'Power' },
    showVoltage && voltage !== null && { testId: 'metric-voltage', value: formatCanonicalNumber(voltage, voltageEntry?.unit), label: voltageEntry?.label ?? 'Voltage' },
    showCurrent && current !== null && { testId: 'metric-current', value: formatCanonicalNumber(current, currentEntry?.unit), label: currentEntry?.label ?? 'Current' },
    energyTile,
  ].filter((tile) => tile !== false)
  const drawerOrder = ['metric-power', 'metric-energy', 'metric-voltage', 'metric-current']
  return inDrawer
    ? [...allMetricTiles].sort((a, b) => drawerOrder.indexOf(a.testId) - drawerOrder.indexOf(b.testId)).slice(0, 3)
    : allMetricTiles
}

type PlugMutation = { mutate: (values: DeviceCommandValue[]) => void }

function createPlugHandlers(canControl: boolean, mutation: PlugMutation) {
  return {
    sendValues(values: DeviceCommandValue[]) {
      if (!canControl) return
      mutation.mutate(values)
    },
    handleChannelToggle(channelIndex: number, currentValue: boolean) {
      if (!canControl) return
      mutation.mutate([canonicalToggle(`${OutletCapabilityKeys.channels}[${channelIndex}].isOn`, !currentValue)])
    },
    handleBacklightToggle(currentValue: boolean) {
      if (!canControl) return
      mutation.mutate([canonicalToggle(OutletCapabilityKeys.backlight, !currentValue)])
    },
    handlePowerOnBehaviorChange(token: string) {
      if (!canControl) return
      mutation.mutate([canonicalEnum(OutletCapabilityKeys.powerOnBehavior, token)])
    },
    handleChildLockChange(token: string) {
      if (!canControl) return
      mutation.mutate([canonicalEnum(OutletCapabilityKeys.childLock, token)])
    },
    handleIndicatorModeChange(option: string) {
      if (!canControl) return
      mutation.mutate([canonicalOpenEnum(OutletCapabilityKeys.indicatorMode, option)])
    },
  }
}

function usePlugControl(device: TypedOutletDevice, canControl: boolean, showExtraInfo: boolean) {
  const { id: deviceId } = device
  const inDrawer = useDrawerPresentation() !== null

  const view = readPlugView(device)
  const { energyEntry } = view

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
  const energyTile = buildEnergyTile(view, energyToday, inDrawer, energyIsCounter)
  const metricTiles = buildMetricTiles(view, energyTile, inDrawer)

  return {
    ...view,
    ...createPlugHandlers(canControl, canonicalCommandMutation),
    device,
    deviceId,
    canControl,
    showExtraInfo,
    inDrawer,
    metricTiles,
    isCommandPending: canonicalCommandMutation.isPending,
  }
}

type PlugContext = ReturnType<typeof usePlugControl>

function isSoleFallbackChannel(c: PlugContext, channel: PlugContext['channels'][number]): boolean {
  return channel.isFallback && c.channels.length === 1
}

function renderCompactSummary(c: PlugContext) {
  const { power, powerUnit, showPower } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      {getCategoryIcon('Outlet', { sx: { fontSize: '1rem', color: 'text.secondary' } })}
      {showPower && power !== null && (
        <Typography variant="caption" color="textSecondary">{formatNumber(power, powerUnit)}</Typography>
      )}
    </Box>
  )
}

function renderCompactChannels(c: PlugContext) {
  const { canControl, channels, handleChannelToggle, power, powerUnit, showPower } = c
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
          {isSoleFallbackChannel(c, channel) ? null : (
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

function channelTitleText(c: PlugContext, channel: PlugContext['channels'][number], nameOnly: boolean): string {
  const { device, inDrawer } = c
  if (!nameOnly) return channel.label
  if (inDrawer) return channel.isOn ? 'On' : 'Off'
  return device.friendlyName ?? 'Power'
}

function renderChannelTitle(c: PlugContext, channel: PlugContext['channels'][number], nameOnly: boolean) {
  const { device, deviceId, inDrawer } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, minWidth: 0 }}>
      <Typography
        noWrap
        title={nameOnly ? (device.friendlyName ?? 'Power') : channel.label}
        variant={nameOnly && inDrawer ? 'h5' : 'body1'}
        sx={{ fontWeight: 700 }}
        data-testid={nameOnly && inDrawer ? 'device-state-text' : undefined}
      >
        {channelTitleText(c, channel, nameOnly)}
      </Typography>
      {isSoleFallbackChannel(c, channel) ? null : (
        <ChannelRenameButton
          deviceId={deviceId}
          channelKey={`${OutletCapabilityKeys.channels}[${channel.index}].isOn`}
          currentName={channel.label}
          isFallback={channel.isFallback}
        />
      )}
    </Box>
  )
}

function renderChannelSubtitle(c: PlugContext, channel: PlugContext['channels'][number], nameOnly: boolean) {
  const { channels, inDrawer, power, powerUnit, showPower } = c
  if (nameOnly && inDrawer) {
    return (
      channel.isOn && showPower && power !== null && (
        <Typography variant="caption" color="successText">
          {`Drawing ${formatNumber(power, powerUnit)} right now`}
        </Typography>
      )
    )
  }
  return (
    <Typography variant="caption" color={channel.isOn ? 'successText' : 'textSecondary'}>
      {channel.isOn ? ON_LABEL : OFF_LABEL}
      {channel.isOn && showPower && power !== null && channels.length === 1 ? ` · ${formatNumber(power, powerUnit)}` : ''}
    </Typography>
  )
}

function renderChannelRow(c: PlugContext, channel: PlugContext['channels'][number]) {
  const { canControl, device, handleChannelToggle, isCommandPending, sendValues } = c
  const nameOnly = isSoleFallbackChannel(c, channel)
  return (
    <Box
      key={channel.index}
      sx={{
        borderRadius: 2,
        bgcolor: channel.isOn ? 'rgba(102, 187, 106, 0.08)' : 'surface.inset',
        border: '1px solid',
        borderColor: channel.isOn ? 'rgba(102, 187, 106, 0.3)' : 'divider',
        transition: 'all 0.2s',
      }}
    >
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', p: 2 }}>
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
            {renderChannelTitle(c, channel, nameOnly)}
            {renderChannelSubtitle(c, channel, nameOnly)}
          </Box>
        </Box>
        <Switch
          checked={channel.isOn}
          onChange={() => { handleChannelToggle(channel.index, channel.isOn) }}
          disabled={!canControl || !channel.controllable || isCommandPending}
          color="success"
          slotProps={{
            input: {
              'aria-label': nameOnly
                ? `Toggle ${device.friendlyName ?? 'Power'}`
                : `Toggle ${channel.label}`,
            }
          }}
        />
      </Box>
      {channel.extraMembers.length > 0 && (
        <Stack spacing={1.5} sx={{ px: 2, pb: 2 }} data-testid={`channel-members-${channel.index}`}>
          {channel.extraMembers.map(([member, entry]) => (
            <ChannelMemberControl key={entry.key} member={member} entry={entry} channelLabel={channel.label} canControl={canControl} onSend={sendValues} />
          ))}
        </Stack>
      )}
    </Box>
  )
}

function renderMetricTiles(c: PlugContext) {
  const { hasAnyMetric, inDrawer, metricTiles, showExtraInfo } = c
  if (!((showExtraInfo || inDrawer) && hasAnyMetric && metricTiles.length > 0)) return null
  return (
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
  )
}

function renderConfigSettings(c: PlugContext) {
  const { backlightEntry, canControl, childLockEntry, configCount, handleBacklightToggle, handleChildLockChange, handleIndicatorModeChange, handlePowerOnBehaviorChange, hasConfigCapability, indicatorModeEntry, powerOnEntry } = c
  if (!hasConfigCapability) return null
  return (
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
  )
}

function renderChannelList(c: PlugContext) {
  const { showChannels, channels } = c
  if (!(showChannels && channels.length > 0)) {
    return <Typography variant="body2" color="textSecondary">No power control available.</Typography>
  }
  return (
    <Stack spacing={1.5}>
      {channels.map((channel) => renderChannelRow(c, channel))}
    </Stack>
  )
}

function renderCompact(c: PlugContext) {
  if (!c.showChannels || c.channels.length === 0) return renderCompactSummary(c)
  return renderCompactChannels(c)
}

export function PlugDeviceControl({
  device,
  canControl,
  compact = false,
  showExtraInfo = true,
}: PlugDeviceControlProps) {
  const context = usePlugControl(device, canControl, showExtraInfo)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={2}>
      {renderChannelList(context)}

      {renderMetricTiles(context)}

      {renderConfigSettings(context)}
    </Stack>
  )
}
